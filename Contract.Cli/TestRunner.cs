using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using Contract.Compiler.Parsing;
using Contract.Compiler.Diagnostics;
using Contract.Compiler.Semantics;
using Contract.Compiler.StandardLibrary;

namespace Contract.Cli
{
    public class TestRunner
    {
        private static readonly Regex ExpectedErrorRegex = new(
            @"//\s*EXPECT-ERROR:\s*(\d+):(\d+)", RegexOptions.Compiled);

        /// <summary>Marks a success test as compile-only (no runtime pass).</summary>
        private static readonly Regex SkipRunRegex = new(
            @"//\s*SKIP-RUN", RegexOptions.Compiled);

        /// <summary>Per-program runtime budget for the execution pass.</summary>
        private static readonly TimeSpan RunTimeout = TimeSpan.FromSeconds(15);

        public static void RunTests()
        {
            Console.WriteLine("\u001b[1;34mRunning Compiler Test Suite...\u001b[0m\n");

            int passed = 0;
            int total = 0;

            var successTests = Directory.Exists("tests/success") ? Directory.GetFiles("tests/success", "*.ct") : Array.Empty<string>();
            var failureTests = Directory.Exists("tests/failure") ? Directory.GetFiles("tests/failure", "*.ct") : Array.Empty<string>();
            var recoveryTests = Directory.Exists("tests/recovery") ? Directory.GetFiles("tests/recovery", "*.ct") : Array.Empty<string>();

            foreach (var test in successTests)
            {
                total++;
                if (RunSingleTest(test, shouldPass: true)) passed++;
            }

            foreach (var test in failureTests)
            {
                total++;
                if (RunSingleTest(test, shouldPass: false)) passed++;
            }

            foreach (var test in recoveryTests)
            {
                total++;
                if (RunRecoveryTest(test)) passed++;
            }

            Console.WriteLine($"\n\u001b[1mTest Results: {passed}/{total} passed\u001b[0m");
            
            if (passed < total)
            {
                Environment.Exit(1);
            }
        }

        /// <summary>
        /// Runs a parser-recovery expectation test: the file carries one or more
        /// <c>// EXPECT-ERROR: line:column</c> markers and must produce exactly
        /// those error diagnostics — no missing cascades and no extra noise.
        /// A compile timeout also fails the test (protects against parser hangs).
        /// </summary>
        private static bool RunRecoveryTest(string path)
        {
            string source = File.ReadAllText(path);
            var expected = new List<(int Line, int Column)>();
            foreach (Match m in ExpectedErrorRegex.Matches(source))
            {
                expected.Add((int.Parse(m.Groups[1].Value), int.Parse(m.Groups[2].Value)));
            }

            DiagnosticBag? diagnostics = null;
            string? failureReason = null;
            try
            {
                var task = Task.Run(() => Contract.Compiler.ProjectCompiler.CompileFile(path,
                    new Contract.Compiler.ProjectCompileOptions { GenerateCode = false }).Diagnostics);
                if (!task.Wait(TimeSpan.FromSeconds(15)))
                {
                    failureReason = "compilation timed out (parser hang?)";
                }
                else
                {
                    diagnostics = task.Result;
                }
            }
            catch (AggregateException ex)
            {
                failureReason = $"compiler threw: {ex.InnerException?.Message ?? ex.Message}";
            }
            catch (Exception ex)
            {
                failureReason = $"compiler threw: {ex.Message}";
            }

            if (diagnostics != null)
                diagnostics.SourceCode = source;

            bool success = false;
            var actual = new List<(int Line, int Column)>();
            if (failureReason == null && diagnostics != null)
            {
                actual = diagnostics.Diagnostics
                    .Where(d => d.Severity == DiagnosticSeverity.Error)
                    .Select(d => (d.Line, d.Column))
                    .OrderBy(x => x.Line).ThenBy(x => x.Column)
                    .ToList();
                var want = expected.OrderBy(x => x.Line).ThenBy(x => x.Column).ToList();
                success = actual.Count == want.Count && actual.SequenceEqual(want);
                if (!success)
                {
                    string fmt(IEnumerable<(int Line, int Column)> xs)
                        => string.Join(", ", xs.Select(x => $"{x.Line}:{x.Column}"));
                    failureReason = $"expected errors [{fmt(want)}] but got [{fmt(actual)}]";
                }
            }

            string status = success ? "\u001b[32m[PASS]\u001b[0m" : "\u001b[31m[FAIL]\u001b[0m";
            Console.WriteLine($"{status} {path} (Expect {expected.Count} error(s) at exact locations)");
            if (!success)
            {
                Console.WriteLine($"\u001b[33m{failureReason}\u001b[0m");
                if (diagnostics != null && actual.Count > 0)
                    diagnostics.ReportToConsole();
            }
            return success;
        }

        private static bool RunSingleTest(string path, bool shouldPass)
        {
            DiagnosticBag diagnostics = new();
            string? source = null;
            string? irText = null;

            try
            {
                // Full pipeline through the shared ProjectCompiler path:
                // lex → parse → imports → assembly-link → analyze → codegen.
                var result = Contract.Compiler.ProjectCompiler.CompileFile(path,
                    new Contract.Compiler.ProjectCompileOptions { GenerateCode = true });
                diagnostics = result.Diagnostics;
                irText = result.IrText;
                source = File.ReadAllText(path);
            }
            catch (Exception ex)
            {
                diagnostics.AddError($"Critical parser crash: {ex.Message}", 0, 0);
            }

            if (source != null)
                diagnostics.SourceCode = source;

            bool failed = diagnostics.HasErrors;
            bool success = (shouldPass && !failed) || (!shouldPass && failed);
            string? runFailure = null;
            bool compileOnly = source != null && SkipRunRegex.IsMatch(source);

            // Success tests also run: a program that compiles but crashes at
            // runtime is not a success. `// SKIP-RUN` opts out (blocking
            // stdin, library-only files, deliberate compile-only cases).
            if (success && shouldPass && !compileOnly && irText != null)
            {
                runFailure = TryRunProgram(irText);
                if (runFailure != null) success = false;
            }

            string status = success ? "\u001b[32m[PASS]\u001b[0m" : "\u001b[31m[FAIL]\u001b[0m";
            string type = shouldPass
                ? (compileOnly ? "(Expect Success, compile only)" : "(Expect Success)")
                : "(Expect Failure)";
            
            Console.WriteLine($"{status} {path} {type}");
            
            if (!success)
            {
                if (shouldPass && failed)
                {
                    Console.WriteLine("\u001b[33mUnexpected errors found:\u001b[0m");
                    diagnostics.ReportToConsole();
                }
                else if (!shouldPass && !failed)
                {
                    Console.WriteLine("\u001b[33mExpected errors but none were found.\u001b[0m");
                }
                else if (runFailure != null)
                {
                    Console.WriteLine($"\u001b[33m{runFailure}\u001b[0m");
                }
            }

            return success;
        }

        /// <summary>
        /// Executes a compiled success test in-process, capturing its output.
        /// Returns null on success, or a failure description (runtime error or
        /// timeout) with the captured output attached.
        /// </summary>
        private static string? TryRunProgram(string irText)
        {
            var previousOut = Console.Out;
            var captured = new StringWriter();
            string? failure = null;
            Console.SetOut(captured);
            try
            {
                var task = Task.Run(() =>
                {
                    var rt = new Contract.Runtime.ContractRuntime();
                    var module = rt.LoadTextModule(irText);
                    rt.RunModule(module);
                });
                try { task.Wait(RunTimeout); } catch { /* inspected below */ }

                if (!task.IsCompleted)
                    failure = $"runtime timed out after {RunTimeout.TotalSeconds:0}s (infinite loop?)";
                else if (task.IsFaulted)
                    failure = $"runtime error: {task.Exception?.GetBaseException().Message}";
            }
            catch (Exception ex)
            {
                failure = $"runtime error: {ex.Message}";
            }
            finally
            {
                Console.SetOut(previousOut);
            }

            if (failure != null)
            {
                var output = captured.ToString();
                if (output.Length > 0)
                {
                    var indented = string.Join("\n", output.Split('\n')
                        .Select(l => l.Length > 0 ? "    " + l : l));
                    failure += "\n  program output:\n" + indented.TrimEnd();
                }
            }
            return failure;
        }
    }
}
