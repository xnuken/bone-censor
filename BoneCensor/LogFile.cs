using System;
using System.IO;
using System.Text;
using Dalamud.Plugin.Services;

namespace BoneCensor;

/// Svc.Log: Dalamud's plugin log, with every line also written to the
/// plugin's own file (bonecensor.log in its config folder). Dalamud's
/// dalamud.log stops being written at ~100 MB until the game restarts;
/// this one keeps going, starting over in bonecensor.old.log at MaxBytes.
/// Any thread.
public sealed class LogFile
{
    private const long MaxBytes = 20L * 1024 * 1024;

    private readonly object gate = new();
    private StreamWriter? writer;
    private long written;
    private bool failed;

    /// Where the file is; empty until the plugin has started.
    public string Path { get; private set; } = string.Empty;

    private static IPluginLog Dalamud => Svc.DalamudLog;

    internal void Open(string folder)
    {
        lock (gate)
        {
            Path = System.IO.Path.Combine(folder, "bonecensor.log");
            Start(append: true);
        }
    }

    internal void Close()
    {
        lock (gate)
        {
            writer?.Dispose();
            writer = null;
        }
    }

    /// Starts the file over, keeping what it had as bonecensor.old.log.
    public void StartOver()
    {
        lock (gate)
        {
            if (Path.Length == 0) return;
            Roll();
        }
    }

    private void Start(bool append)
    {
        try
        {
            Directory.CreateDirectory(System.IO.Path.GetDirectoryName(Path)!);
            var stream = new FileStream(Path, append ? FileMode.Append : FileMode.Create, FileAccess.Write,
                                        FileShare.ReadWrite | FileShare.Delete);
            writer = new StreamWriter(stream, new UTF8Encoding(false)) { AutoFlush = true };
            written = stream.Length;
            failed = false;
        }
        catch (Exception ex)
        {
            // Logged once to Dalamud; the file is left alone after that.
            if (!failed) Dalamud.Warning(ex, $"[BoneCensor] Can't write {Path}");
            failed = true;
            writer = null;
        }
    }

    private void Roll()
    {
        writer?.Dispose();
        writer = null;
        try
        {
            File.Move(Path, System.IO.Path.ChangeExtension(Path, ".old.log"), overwrite: true);
        }
        catch (IOException)
        {
            // Nothing to keep, or it's open elsewhere: overwritten below.
        }

        Start(append: false);
    }

    private void Write(string level, Exception? ex, string message)
    {
        lock (gate)
        {
            if (writer == null) return;
            var line = $"{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff} [{level}] {message}";
            if (ex != null) line += Environment.NewLine + ex;
            try
            {
                writer.WriteLine(line);
                written += Encoding.UTF8.GetByteCount(line) + 1;
                if (written > MaxBytes) Roll();
            }
            catch (Exception)
            {
                // A full disk or the like: stop trying rather than throw
                // from a log call.
                writer?.Dispose();
                writer = null;
            }
        }
    }

    public void Verbose(string message) { Dalamud.Verbose(message); Write("VRB", null, message); }
    public void Debug(string message) { Dalamud.Debug(message); Write("DBG", null, message); }
    public void Debug(Exception? ex, string message) { Dalamud.Debug(ex, message); Write("DBG", ex, message); }
    public void Info(string message) => Information(message);
    public void Information(string message) { Dalamud.Information(message); Write("INF", null, message); }
    public void Information(Exception? ex, string message) { Dalamud.Information(ex, message); Write("INF", ex, message); }
    public void Warning(string message) { Dalamud.Warning(message); Write("WRN", null, message); }
    public void Warning(Exception? ex, string message) { Dalamud.Warning(ex, message); Write("WRN", ex, message); }
    public void Error(string message) { Dalamud.Error(message); Write("ERR", null, message); }
    public void Error(Exception? ex, string message) { Dalamud.Error(ex, message); Write("ERR", ex, message); }
}
