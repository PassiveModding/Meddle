using System.Reflection;
using System.Text;
using Meddle.Logging;
using Meddle.Plugin.Models.Layout;
using Microsoft.Extensions.Logging;

namespace Meddle.Plugin.Utils;

/// <summary>
/// Writes everything logged during one export into export.log in the output folder
/// </summary>
public sealed class ExportLogSession : IDisposable
{
    // flows into Task.Run and Parallel workers, so other tabs' logs don't land in this file
    private static readonly AsyncLocal<ExportLogSession?> Current = new();

    private readonly StreamWriter writer;
    private readonly object writeLock = new();
    private readonly DateTime startedAt = DateTime.Now;
    private int warnings;
    private int errors;
    private bool disposed;

    public string FilePath { get; }
    public string Outcome { get; set; } = "Finished";

    private ExportLogSession(string filePath)
    {
        FilePath = filePath;
        // appended in case the same folder is picked twice
        var stream = new FileStream(filePath, FileMode.Append, FileAccess.Write, FileShare.Read);
        writer = new StreamWriter(stream, new UTF8Encoding(false)) { AutoFlush = true };
    }

    public static ExportLogSession? Begin(string outDir)
    {
        try
        {
            Directory.CreateDirectory(outDir);
            var session = new ExportLogSession(Path.Combine(outDir, "export.log"));
            Current.Value = session;
            return session;
        }
        catch (Exception e)
        {
            MeddleLog.GetLogger<ExportLogSession>().LogWarning(e, "Failed to create export log in {Path}", outDir);
            return null;
        }
    }

    /// <summary>
    /// Runs the export with a log file in outDir. A failed export is recorded in the file and rethrown.
    /// </summary>
    public static void Run(string outDir, Configuration.ExportConfiguration? config, IEnumerable<string> context,
                           CancellationToken cancellationToken, Action action)
    {
        using var session = Begin(outDir);
        session?.WriteHeader(config, context);
        try
        {
            action();
            if (session != null && cancellationToken.IsCancellationRequested)
            {
                session.Outcome = "Cancelled";
            }
        }
        catch (Exception e)
        {
            session?.Fail(e);
            throw;
        }
    }

    public static IEnumerable<string> DescribeInstances(IReadOnlyCollection<ParsedInstance> instances)
    {
        yield return $"Instances ({instances.Count}):";
        foreach (var group in instances.GroupBy(x => x.Type).OrderBy(g => g.Key))
        {
            yield return $"  {group.Key}: {group.Count()}";
        }
    }

    public static void Write(LogLevel level, string category, string message, Exception? exception)
    {
        Current.Value?.WriteEntry(level, FormatLine(level, category, message, exception));
    }

    public void Fail(Exception exception)
    {
        Outcome = "Failed";
        WriteEntry(LogLevel.Error, FormatLine(LogLevel.Error, nameof(ExportLogSession), "Export failed", exception));
    }

    private static string FormatLine(LogLevel level, string category, string message, Exception? exception)
    {
        var line = $"{DateTime.Now:HH:mm:ss.fff} [{level}] [{category}] {message}";
        return exception != null ? $"{line}\n{exception}" : line;
    }

    private void WriteHeader(Configuration.ExportConfiguration? config, IEnumerable<string> context)
    {
        WriteLine("==== Meddle export ====");
        WriteLine($"Version: {typeof(ExportLogSession).Assembly.GetName().Version}");
        WriteLine($"Started: {startedAt:yyyy-MM-dd HH:mm:ss}");
        foreach (var line in context)
        {
            WriteLine(line);
        }

        if (config != null)
        {
            WriteLine("Settings:");
            var props = typeof(Configuration.ExportConfiguration).GetProperties()
                                                                  .Where(p => !p.IsDefined(typeof(ObsoleteAttribute)));
            foreach (var prop in props)
            {
                WriteLine($"  {prop.Name}: {prop.GetValue(config)}");
            }
        }

        WriteLine("==== Log ====");
    }

    private void WriteEntry(LogLevel level, string line)
    {
        if (level == LogLevel.Warning) Interlocked.Increment(ref warnings);
        if (level >= LogLevel.Error) Interlocked.Increment(ref errors);
        WriteLine(line);
    }

    private void WriteLine(string line)
    {
        lock (writeLock)
        {
            if (disposed) return;
            writer.WriteLine(line);
        }
    }

    public void Dispose()
    {
        WriteLine($"==== {Outcome} in {DateTime.Now - startedAt:hh\\:mm\\:ss}, {warnings} warning(s), {errors} error(s) ====");
        lock (writeLock)
        {
            if (disposed) return;
            disposed = true;
            writer.Dispose();
        }

        Current.Value = null;
    }
}
