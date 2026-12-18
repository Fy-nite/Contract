using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;

namespace Contract.Compiler.Diagnostics
{
    public enum DiagnosticSeverity
    {
        Error,
        Warning,
        Info,
        CompTimeError,
        ExpectedRuntimeError
    }

    public class Diagnostic
    {
        public DiagnosticSeverity Severity { get; }
        public string Code { get; }
        public string Message { get; }
        public int Line { get; }
        public int Column { get; }
        public int EndLine { get; }
        public int EndColumn { get; }
        public string? SourceFile { get; }

        public Diagnostic(DiagnosticSeverity severity, string message, int line, int column,
            string? sourceFile = null, string? code = null, int endLine = 0, int endColumn = 0)
        {
            Severity = severity;
            Code = code ?? DefaultCode(severity);
            Message = message;
            Line = line;
            Column = column;
            SourceFile = sourceFile;
            EndLine = endLine > 0 ? endLine : line;
            EndColumn = endColumn > 0 ? endColumn : column + 1;
        }

        private static string DefaultCode(DiagnosticSeverity severity) => severity switch
        {
            DiagnosticSeverity.Error => "CT0001",
            DiagnosticSeverity.Warning => "CT0002",
            DiagnosticSeverity.Info => "CT0003",
            _ => "CT0000",
        };

        public override string ToString()
        {
            var file = SourceFile != null ? $"{SourceFile}:" : "";
            return $"{file}{Line}:{Column}: {Severity.ToString().ToLower()}: {Message}";
        }
    }

    public class DiagnosticBag
    {
        private readonly List<Diagnostic> _diagnostics = new();
        private readonly HashSet<string> _emitted = new(StringComparer.Ordinal);
        private int _errorCount;

        public IReadOnlyList<Diagnostic> Diagnostics => _diagnostics;

        public bool HasErrors => _errorCount > 0;

        /// <summary>Number of error-severity diagnostics recorded so far.</summary>
        public int ErrorCount => _errorCount;

        public string? SourceCode { get; set; }

        /// <summary>Reporter format used by <see cref="ReportToConsole"/> /
        /// <see cref="ReportWarningsToConsole"/>: <c>text</c> (default) or <c>json</c>.</summary>
        public static string ConsoleFormat { get; set; } = "text";

        private readonly Dictionary<string, string> _sources = new(StringComparer.OrdinalIgnoreCase);

        /// <summary>Registers a source file's text so diagnostics attributed to it
        /// can render the correct source-line snippet (project builds have many files).</summary>
        public void SetSource(string? filePath, string source)
        {
            if (!string.IsNullOrEmpty(filePath)) _sources[filePath] = source;
        }

        private string? SourceFor(Diagnostic diagnostic)
        {
            if (diagnostic.SourceFile != null && _sources.TryGetValue(diagnostic.SourceFile, out var source))
                return source;
            return SourceCode;
        }

        /// <summary>Returns the registered text of a source file (falling back to
        /// <see cref="SourceCode"/> when the file has no registered source).</summary>
        public string? GetSource(string? filePath)
        {
            if (!string.IsNullOrEmpty(filePath) && _sources.TryGetValue(filePath, out var source))
                return source;
            return SourceCode;
        }

        /// <summary>True when an error-severity diagnostic was already recorded
        /// at this exact position (used to avoid stacking delimiter errors on
        /// the same token). File paths compare case-insensitively on Windows.</summary>
        public bool HasErrorAt(int line, int column, string? sourceFile = null)
        {
            string Normalize(string? path)
            {
                if (path == null) return "";
                string p = path.Replace('\\', '/');
                return OperatingSystem.IsWindows() ? p.ToLowerInvariant() : p;
            }

            string fileKey = Normalize(sourceFile);
            foreach (var d in _diagnostics)
            {
                if (d.Severity != DiagnosticSeverity.Error) continue;
                if (d.Line != line || d.Column != column) continue;
                if (Normalize(d.SourceFile) == fileKey) return true;
            }
            return false;
        }

        private bool TryRecord(Diagnostic diagnostic)
        {
            // Identical diagnostics at the same location are noise (a broken
            // declaration visited by two passes, a warning reported twice by
            // the build driver). Keep the first one only. File paths compare
            // case-insensitively on Windows so Main.ct / main.ct are the same
            // file for dedup purposes.
            string fileKey = diagnostic.SourceFile == null
                ? ""
                : OperatingSystem.IsWindows()
                    ? diagnostic.SourceFile.Replace('\\', '/').ToLowerInvariant()
                    : diagnostic.SourceFile.Replace('\\', '/');
            string key = $"{diagnostic.Severity}\u001f{fileKey}\u001f{diagnostic.Line}\u001f{diagnostic.Column}\u001f{diagnostic.Message}";
            if (!_emitted.Add(key)) return false;
            _diagnostics.Add(diagnostic);
            if (diagnostic.Severity == DiagnosticSeverity.Error) _errorCount++;
            return true;
        }

        public void AddError(string message, int line, int column, string? sourceFile = null,
            string? code = null, int endLine = 0, int endColumn = 0)
        {
            TryRecord(new Diagnostic(DiagnosticSeverity.Error, message, line, column, sourceFile,
                code ?? "CT0001", endLine, endColumn));
        }

        public void AddWarning(string message, int line, int column, string? sourceFile = null,
            string? code = null, int endLine = 0, int endColumn = 0)
        {
            TryRecord(new Diagnostic(DiagnosticSeverity.Warning, message, line, column, sourceFile,
                code ?? "CT0002", endLine, endColumn));
        }

        public void AddInfo(string message, int line, int column, string? sourceFile = null,
            string? code = null, int endLine = 0, int endColumn = 0)
        {
            TryRecord(new Diagnostic(DiagnosticSeverity.Info, message, line, column, sourceFile,
                code ?? "CT0003", endLine, endColumn));
        }

        /// <summary>Re-adds an existing diagnostic (used when carrying forward
        /// diagnostics for files that were not re-analyzed in an incremental compile).
        /// Duplicates are dropped by the same dedup rule as Add*.</summary>
        public void AddDiagnostic(Diagnostic diagnostic)
        {
            TryRecord(diagnostic);
        }

        /// <summary>Serializes diagnostics as a JSON array (for CI / tooling).</summary>
        public string ToJson(bool includeErrors = true, bool includeNonErrors = true)
        {
            var payload = OrderedDiagnostics()
                .Where(d => (includeErrors && d.Severity == DiagnosticSeverity.Error)
                            || (includeNonErrors && d.Severity != DiagnosticSeverity.Error))
                .Select(d => new
                {
                    severity = d.Severity.ToString().ToLowerInvariant(),
                    code = d.Code,
                    message = d.Message,
                    file = d.SourceFile,
                    line = d.Line,
                    column = d.Column,
                    endLine = d.EndLine,
                    endColumn = d.EndColumn,
                })
                .ToList();
            return JsonSerializer.Serialize(payload);
        }

        private IEnumerable<Diagnostic> OrderedDiagnostics()
            => _diagnostics
                .OrderBy(d => d.SourceFile ?? "", StringComparer.OrdinalIgnoreCase)
                .ThenBy(d => d.Line)
                .ThenBy(d => d.Column);

        private static bool ColorEnabled =>
            !Console.IsErrorRedirected && string.IsNullOrEmpty(Environment.GetEnvironmentVariable("NO_COLOR"));

        private static string Paint(string ansi, string text)
            => ColorEnabled ? ansi + text + "\u001b[0m" : text;

        private static string SeverityColor(DiagnosticSeverity severity) => severity switch
        {
            DiagnosticSeverity.Error => "\u001b[31;1m", // Bold Red
            DiagnosticSeverity.Warning => "\u001b[33;1m", // Bold Yellow
            DiagnosticSeverity.CompTimeError => "\u001b[30;1m", // Bold Grey
            DiagnosticSeverity.Info => "\u001b[36;1m", // Bold Cyan
            _ => "\u001b[34;1m" // Bold Blue
        };

        private void WriteTextToConsole(Diagnostic diagnostic, bool withSnippet)
        {
            string color = SeverityColor(diagnostic.Severity);
            string head = $"{diagnostic.Severity.ToString().ToLowerInvariant()}[{diagnostic.Code}]";
            Console.Error.WriteLine($"{Paint(color, head)}: {diagnostic.Message}");

            string fileInfo = diagnostic.SourceFile ?? "source";
            Console.Error.WriteLine($"  {Paint("\u001b[34m", "-->" )} {fileInfo}:{diagnostic.Line}:{diagnostic.Column}");

            if (withSnippet)
            {
                var lines = SourceFor(diagnostic)?.Split('\n');
                if (lines != null && diagnostic.Line > 0 && diagnostic.Line <= lines.Length)
                {
                    string sourceLine = lines[diagnostic.Line - 1].TrimEnd();
                    string padding = new string(' ', diagnostic.Line.ToString().Length);

                    Console.Error.WriteLine(Paint("\u001b[34m", $"{padding} |"));
                    Console.Error.WriteLine($"{Paint("\u001b[34m", diagnostic.Line.ToString())} | {sourceLine}");

                    int width = Math.Max(1, diagnostic.EndLine == diagnostic.Line
                        ? diagnostic.EndColumn - diagnostic.Column
                        : 1);
                    string pointer = new string(' ', Math.Max(0, diagnostic.Column - 1))
                        + "^" + new string('~', width - 1);
                    Console.Error.WriteLine($"{Paint("\u001b[34m", $"{padding} |")} {Paint(color, pointer)}");
                }
            }
            Console.Error.WriteLine();
        }

        /// <summary>Reports warnings and info (not errors) to the console. Used after a
        /// successful compile so developers see warnings without a failure.</summary>
        public void ReportWarningsToConsole()
        {
            if (ConsoleFormat.Equals("json", StringComparison.OrdinalIgnoreCase))
            {
                Console.Error.WriteLine(ToJson(includeErrors: false));
                return;
            }

            foreach (var diagnostic in OrderedDiagnostics().Where(d => d.Severity != DiagnosticSeverity.Error))
                WriteTextToConsole(diagnostic, withSnippet: false);
        }

        public void ReportToConsole()
        {
            if (ConsoleFormat.Equals("json", StringComparison.OrdinalIgnoreCase))
            {
                Console.Error.WriteLine(ToJson());
                return;
            }

            foreach (var diagnostic in OrderedDiagnostics())
                WriteTextToConsole(diagnostic, withSnippet: true);
        }
    }
}
