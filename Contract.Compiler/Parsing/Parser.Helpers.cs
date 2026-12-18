using System;
using System.Collections.Generic;
using System.Linq;
using Contract.Compiler.AST;
using Contract.Compiler.Diagnostics;

namespace Contract.Compiler.Parsing
{
    partial class Parser
    {
        private string ParseType()
        {
            // Delegate type: <Delegate(params) -> return>
            if (Match(TokenType.Less))
            {
                int line = Previous.Line;
                int column = Previous.Column;
                Consume(TokenType.Identifier, "Expected 'Delegate' after '<' in delegate type");
                if (Previous.Text != "Delegate")
                {
                    AddError($"Expected 'Delegate' after '<' in delegate type, got '{Previous.Text}'", line, column);
                }
                var fnType = ParseType();
                Consume(TokenType.Greater, "Expected '>' after delegate type");
                return $"Delegate<{fnType}>";
            }

            if (Match(TokenType.LParen))
            {
                var paramTypes = new List<string>();
                if (!Check(TokenType.RParen))
                {
                    do
                    {
                        if (Check(TokenType.Identifier) && CheckNext(TokenType.Colon))
                        {
                            Advance();
                            Advance();
                        }
                        paramTypes.Add(ParseType());
                    } while (Match(TokenType.Comma));
                }
                Consume(TokenType.RParen, "Expected ')' after function parameter types");
                if (Match(TokenType.Arrow))
                {
                    var returnType = ParseType();
                    return $"({string.Join(", ", paramTypes)}) -> {returnType}";
                }
                return $"({string.Join(", ", paramTypes)})";
            }

            Consume(TokenType.Identifier, "Expected type name");
            string type = Previous.Text;

            while (Match(TokenType.Dot))
            {
                Consume(TokenType.Identifier, "Expected identifier after '.' in type name");
                type += "." + Previous.Text;
            }

            if (Match(TokenType.Less))
            {
                type += "<";
                bool malformed = false;
                while (!Check(TokenType.Greater) && !Check(TokenType.GreaterGreater) && !IsAtEnd())
                {
                    int before = _current;
                    type += ParseType();
                    if (Match(TokenType.Comma))
                    {
                        type += ", ";
                        continue;
                    }
                    if (!Check(TokenType.Greater) && !Check(TokenType.GreaterGreater))
                    {
                        // The source has something other than ',' or '>' after
                        // a type argument (e.g. `List<int = null`). Report once
                        // and stop; continuing would spin forever on the token.
                        var anchor = _current > 0 ? Previous : Current;
                        AddError("Expected ',' or '>' after generic type argument", anchor.Line, anchor.EndColumn);
                        malformed = true;
                        break;
                    }
                    if (_current == before) break; // defensive: no progress
                }
                if (Check(TokenType.GreaterGreater))
                    SplitGreaterGreater();
                if (!malformed)
                    Consume(TokenType.Greater, "Expected '>' after generic type arguments");
                type += ">";
            }

            while (Match(TokenType.LBracket))
            {
                Consume(TokenType.RBracket, "Expected ']' after '[' in type");
                type += "[]";
            }
            return type;
        }

        private BlockStatement ParseBlock()
        {
            var block = new BlockStatement(Current.Line, Current.Column);

            while (!Check(TokenType.RBrace) && !AtBlockBoundary())
            {
                int startPos = _current;
                block.Statements.Add(ParseStatement());
                if (_current == startPos && !IsAtEnd())
                {
                    AddError($"Unexpected token in block: {Current.Type}", Current.Line, Current.Column);
                    RecoverStatement();
                }
            }

            ExpectClosing(TokenType.RBrace, "Expected '}' after block");

            return block;
        }

        /// <summary>
        /// Consumes a statement-terminating <c>;</c>. On failure the error is
        /// reported where the semicolon belongs (just past the previous token)
        /// rather than at whatever token follows, and the rest of that physical
        /// line is skipped so a single missing semicolon doesn't turn every
        /// following token into its own error. The first token of the next
        /// line is left alone — it is normally the next valid statement.
        /// </summary>
        private void ExpectSemicolon(string message, int errorsBefore = -1)
        {
            if (Check(TokenType.Semicolon))
            {
                Advance();
                return;
            }

            // A malformed token was already diagnosed by the lexer (e.g. an
            // unterminated string). Don't add a secondary "Expected ';'".
            if (_current > 0 && Previous.HasError) return;

            // If the expression/declaration before the semicolon already
            // reported an error, don't pile a secondary "Expected ';'" on top;
            // just recover to the end of its line.
            if (errorsBefore >= 0 && _diagnostics.ErrorCount > errorsBefore)
            {
                RecoverLine();
                return;
            }

            var anchor = _current > 0 ? Previous : Current;
            AddError(message, anchor.Line, anchor.EndColumn);
            SkipRestOfLine(anchor.Line);
        }

        /// <summary>
        /// Skips the remainder of the current physical line after a parse
        /// failure. Enclosing delimiters and switch arm boundaries are left
        /// untouched so the enclosing parser can still close its construct.
        /// </summary>
        private void SkipRestOfLine(int line)
        {
            while (!IsAtEnd() && Current.Line == line)
            {
                var type = Current.Type;
                if (type is TokenType.RBrace or TokenType.RParen or TokenType.RBracket
                    or TokenType.Case or TokenType.Else)
                    return;

                bool semicolon = type == TokenType.Semicolon;
                Advance();
                if (semicolon) return;
            }
        }

        /// <summary>
        /// Recovers from a malformed statement that consumed at least one
        /// token: skip the rest of the line it ended on. Used when the
        /// statement's own parser already emitted an error.
        /// </summary>
        private void RecoverLine()
        {
            if (IsAtEnd()) return;
            // Only skip trailing tokens on the same physical line. If the
            // current token is already on a later line it is the next valid
            // statement — leave it for the block loop to parse.
            if (_current > 0 && Previous.Line == Current.Line)
                SkipRestOfLine(Current.Line);
        }

        private void ExpectClosing(TokenType type, string message)
        {
            if (Check(type))
            {
                Advance();
                return;
            }

            // Missing closing delimiter: report at the end of the last token
            // that belonged to the construct and leave the current token
            // unconsumed — it belongs to the enclosing scope.
            var anchor = _current > 0 ? Previous : Current;
            AddError(message, anchor.Line, anchor.EndColumn);
        }

        /// <summary>
        /// Tokens that begin the next contract member / declaration (or close
        /// an enclosing expression), and therefore cannot start a statement
        /// inside an open block. Encountering one while a block is still open
        /// means its closing <c>}</c> was forgotten; stop the block there so
        /// the next declaration parses cleanly instead of being swallowed.
        /// </summary>
        private bool AtDeclarationBoundary()
        {
            if (IsAtEnd()) return true;
            return Current.Type is TokenType.Contract or TokenType.Struct or TokenType.Enum
                or TokenType.Namespace or TokenType.Import or TokenType.Export or TokenType.Extend
                or TokenType.Type or TokenType.Types
                or TokenType.Public or TokenType.Private or TokenType.Protected or TokenType.Internal
                or TokenType.Static or TokenType.Constructor or TokenType.Invariant
                or TokenType.Catch or TokenType.Finally
                or TokenType.RParen or TokenType.RBracket
                || CheckFn();
        }

        /// <summary>Block-level boundary also includes switch-arm and else
        /// markers, which terminate an enclosing statement block.</summary>
        private bool AtBlockBoundary()
        {
            if (AtDeclarationBoundary()) return true;
            if (Current.Type is TokenType.Case or TokenType.Else) return true;
            // `name: Type;` at statement level is a contract/struct field,
            // not a statement — signals a missing '}' before a field member.
            if (Current.Type == TokenType.Identifier && CheckNext(TokenType.Colon)) return true;
            return false;
        }

        /// <summary>Tokens that begin a top-level declaration (a contract
        /// missing its closing brace must stop before the next one).</summary>
        private bool AtContractBoundary()
        {
            if (IsAtEnd()) return true;
            return Current.Type is TokenType.Contract or TokenType.Namespace or TokenType.Import
                or TokenType.Export or TokenType.Extend or TokenType.Type or TokenType.Types;
        }

        /// <summary>Boundary for field/body lists (structs, enums, sum types,
        /// indexer accessors): anything that starts the next member or top-level
        /// declaration and cannot be a member of the open body.</summary>
        private bool AtMemberBoundary()
        {
            if (IsAtEnd()) return true;
            if (AtContractBoundary()) return true;
            return Current.Type is TokenType.Struct or TokenType.Enum
                or TokenType.Public or TokenType.Private or TokenType.Protected or TokenType.Internal
                or TokenType.Static or TokenType.Constructor or TokenType.Invariant
                or TokenType.Var or TokenType.Let or TokenType.Const
                or TokenType.RParen or TokenType.RBracket
                || CheckFn();
        }

        /// <summary>
        /// Panic recovery when a block statement made no progress: drop the
        /// offending token and skip the remainder of its line.
        /// </summary>
        private void RecoverStatement()
        {
            if (IsAtEnd() || Check(TokenType.RBrace)) return;
            if (AtBlockBoundary()) return;
            int line = Current.Line;
            Advance();
            SkipRestOfLine(line);
        }

        private bool Match(params TokenType[] types)
        {
            foreach (var type in types)
            {
                if (Check(type))
                {
                    Advance();
                    return true;
                }
            }
            return false;
        }

        private bool Check(TokenType type)
        {
            if (IsAtEnd()) return false;
            return Current.Type == type;
        }

        private bool CheckNext(TokenType type)
        {
            if (IsAtEnd() || _current + 1 >= Tokens.Count) return false;
            return Tokens[_current + 1].Type == type;
        }

        private Token Advance()
        {
            if (!IsAtEnd()) _current++;
            return Previous;
        }

        private void SplitGreaterGreater()
            => _ctx.SplitGreaterGreater();

        private Token Consume(TokenType type, string message)
        {
            if (Check(type)) return Advance();
            
            // If an inner parser already reported an error at this exact token
            // (e.g. the ')' of a nested paren failed before the outer ')' was
            // checked), don't stack a second delimiter error on the same spot.
            if (!_diagnostics.HasErrorAt(Current.Line, Current.Column, _sourceFile))
                AddError(message, Current.Line, Current.Column);
            return new Token(TokenType.Identifier, "", Current.Line, Current.Column);
        }

        private void Synchronize()
        {
            int startLine = Current.Line;
            Advance();

            while (!IsAtEnd())
            {
                if (Previous.Type == TokenType.Semicolon) return;

                if (Current.Type is TokenType.Contract or TokenType.Import or TokenType.If or TokenType.While or TokenType.Return or TokenType.Var or TokenType.Let or TokenType.Const or TokenType.Switch or TokenType.For or TokenType.Static or TokenType.Public or TokenType.Private or TokenType.Protected or TokenType.Internal or TokenType.Export)
                    return;
                if (CheckFn())
                    return;

                if (Current.Line > startLine && Current.Type == TokenType.Identifier)
                {
                    return;
                }

                Advance();
            }
        }

        private bool IsAtEnd() => Current.Type == TokenType.EOF;

        private bool CheckFn()
            => Current.Type == TokenType.Identifier && Current.Text == "fn"
               && _current + 1 < Tokens.Count && Tokens[_current + 1].Type == TokenType.Identifier;

        private bool MatchFn()
        {
            if (CheckFn()) { Advance(); return true; }
            return false;
        }

        private bool CheckFnLambda()
            => Current.Type == TokenType.Identifier && Current.Text == "fn"
               && _current + 1 < Tokens.Count && Tokens[_current + 1].Type == TokenType.LParen;

        // ── Constant folding helpers (used by declarations) ──────────

        /// <summary>
        /// Best-effort type inference from an expression for contract-scope lambda desugaring.
        /// Returns null when the type cannot be inferred.
        /// </summary>
        private string? InferTypeFromExpression(Expression expr)
        {
            return expr switch
            {
                LiteralExpression lit => lit.Value switch
                {
                    int => "int",
                    double => "double",
                    string => "string",
                    bool => "bool",
                    _ => null
                },
                BinaryExpression b => InferTypeFromExpression(b.Left),
                UnaryExpression u => InferTypeFromExpression(u.Operand),
                IdentifierExpression id => id.Name,
                _ => null
            };
        }

        private bool TryFoldConstant(Expression expr, ContractDeclaration contract, out object? value)
        {
            switch (expr)
            {
                case LiteralExpression lit:
                    value = lit.Value;
                    return true;

                case IdentifierExpression id:
                {
                    var field = contract.Fields.FirstOrDefault(f => f.IsConst && f.IsStatic && f.Name == id.Name);
                    if (field == null)
                    {
                        value = null;
                        return false;
                    }
                    value = field.ConstantValue;
                    return true;
                }

                case UnaryExpression unary:
                {
                    if (!TryFoldConstant(unary.Operand, contract, out object? operand))
                    {
                        value = null;
                        return false;
                    }
                    switch (unary.Operator)
                    {
                        case "-" when operand is int i: value = -i; return true;
                        case "-" when operand is double d: value = -d; return true;
                        case "!" when operand is bool b: value = !b; return true;
                        default: value = null; return false;
                    }
                }

                case BinaryExpression bin:
                {
                    if (bin.Operator is "&&" or "||")
                    {
                        if (!TryFoldConstant(bin.Left, contract, out object? lhs) || lhs is not bool leftBool)
                        {
                            value = null;
                            return false;
                        }
                        if ((bin.Operator == "&&" && !leftBool) || (bin.Operator == "||" && leftBool))
                        {
                            value = bin.Operator == "&&" ? false : true;
                            return true;
                        }
                        if (!TryFoldConstant(bin.Right, contract, out object? rhs) || rhs is not bool rightBool)
                        {
                            value = null;
                            return false;
                        }
                        value = bin.Operator == "&&" ? leftBool && rightBool : leftBool || rightBool;
                        return true;
                    }

                    if (!TryFoldConstant(bin.Left, contract, out object? left) ||
                        !TryFoldConstant(bin.Right, contract, out object? right))
                    {
                        value = null;
                        return false;
                    }
                    return FoldConstantBinary(bin.Operator, left, right, out value);
                }

                default:
                    value = null;
                    return false;
            }
        }

        private bool FoldConstantBinary(string op, object? left, object? right, out object? value)
        {
            value = null;

            if (op is "==" or "!=")
            {
                bool equal = left switch
                {
                    int a when right is double b => a == b,
                    double a when right is int b => a == b,
                    int a when right is int b => a == b,
                    double a when right is double b => a == b,
                    string a when right is string b => a == b,
                    bool a when right is bool b => a == b,
                    null when right == null => true,
                    _ => false
                };
                value = op == "==" ? equal : !equal;
                return true;
            }

            if (op is "<" or "<=" or ">" or ">=")
            {
                int cmp = (left, right) switch
                {
                    (int a, int b) => a.CompareTo(b),
                    (double a, double b) => a.CompareTo(b),
                    (int a, double b) => a.CompareTo(b),
                    (double a, int b) => a.CompareTo(b),
                    (string a, string b) => string.CompareOrdinal(a, b),
                    _ => int.MinValue
                };
                if (cmp == int.MinValue)
                    return false;
                value = op switch
                {
                    "<" => cmp < 0,
                    "<=" => cmp <= 0,
                    ">" => cmp > 0,
                    _ => cmp >= 0
                };
                return true;
            }

            if (op == "+" && (left is string || right is string))
            {
                string ls = left is string lc ? UnquoteConstant(lc) : ConstantToText(left);
                string rs = right is string rc ? UnquoteConstant(rc) : ConstantToText(right);
                value = "\"" + ls + rs + "\"";
                return true;
            }

            if (left is int li && right is int ri)
            {
                switch (op)
                {
                    case "+": value = li + ri; return true;
                    case "-": value = li - ri; return true;
                    case "*": value = li * ri; return true;
                    case "/":
                        if (ri == 0) return false;
                        value = li / ri;
                        return true;
                    case "%":
                        if (ri == 0) return false;
                        value = li % ri;
                        return true;
                    case "<<":
                        value = li << ri;
                        return true;
                    case "|":
                        value = li | ri;
                        return true;
                }
                return false;
            }

            if ((left is int || left is double) && (right is int || right is double))
            {
                double ld = Convert.ToDouble(left, System.Globalization.CultureInfo.InvariantCulture);
                double rd = Convert.ToDouble(right, System.Globalization.CultureInfo.InvariantCulture);
                switch (op)
                {
                    case "+": value = ld + rd; return true;
                    case "-": value = ld - rd; return true;
                    case "*": value = ld * rd; return true;
                    case "/":
                        if (rd == 0.0) return false;
                        value = ld / rd;
                        return true;
                    case "%":
                        if (rd == 0.0) return false;
                        value = ld % rd;
                        return true;
                }
            }

            return false;
        }

        private static string ConstantToText(object? value) => value switch
        {
            null => "null",
            bool b => b ? "true" : "false",
            int i => i.ToString(System.Globalization.CultureInfo.InvariantCulture),
            double d => d.ToString(System.Globalization.CultureInfo.InvariantCulture),
            string s => s,
            _ => ""
        };

        private static string UnquoteConstant(string s)
            => s.Length >= 2 && s[0] == '"' && s[^1] == '"' ? s[1..^1] : s;

        private static string? ConstValueTypeName(object? value) => value switch
        {
            int => "int",
            double => "double",
            string => "string",
            bool => "bool",
            _ => null
        };

        private static bool ConstantTypeMatches(string annotation, object? value)
        {
            string? actual = ConstValueTypeName(value);
            if (actual == null) return true;
            return annotation == actual;
        }
    }
}
