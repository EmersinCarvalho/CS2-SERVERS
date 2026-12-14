using System.Text;

namespace CS2Servers.Core.Observation;

public sealed class RotatingLogWriter : IDisposable
{
    private readonly string filePath;
    private readonly long maxFileBytes;
    private readonly int maxFiles;
    private readonly object sync = new();
    private StreamWriter? writer;
    private long currentSize;
    private bool disposed;

    public RotatingLogWriter(string filePath, long maxFileBytes = 10L * 1024 * 1024, int maxFiles = 5)
    {
        if (maxFileBytes < 256) throw new ArgumentOutOfRangeException(nameof(maxFileBytes));
        if (maxFiles < 1) throw new ArgumentOutOfRangeException(nameof(maxFiles));

        this.filePath = Path.GetFullPath(filePath);
        this.maxFileBytes = maxFileBytes;
        this.maxFiles = maxFiles;
    }

    public void WriteLine(string line)
    {
        lock (sync)
        {
            if (disposed) return;
            EnsureOpen();
            byte[] encoded = Encoding.UTF8.GetBytes(line + Environment.NewLine);
            if (currentSize > 0 && currentSize + encoded.Length > maxFileBytes)
                Rotate();

            writer!.WriteLine(line);
            writer.Flush();
            currentSize += encoded.Length;
        }
    }

    private void EnsureOpen()
    {
        if (writer is not null) return;
        Directory.CreateDirectory(Path.GetDirectoryName(filePath)!);
        var stream = new FileStream(filePath, FileMode.Append, FileAccess.Write, FileShare.ReadWrite);
        currentSize = stream.Length;
        writer = new StreamWriter(stream, new UTF8Encoding(false)) { AutoFlush = false };
    }

    private void Rotate()
    {
        writer?.Dispose();
        writer = null;

        string oldest = $"{filePath}.{maxFiles}";
        if (File.Exists(oldest)) File.Delete(oldest);

        for (int i = maxFiles - 1; i >= 1; i--)
        {
            string src = $"{filePath}.{i}";
            string dst = $"{filePath}.{i + 1}";
            if (File.Exists(src)) File.Move(src, dst, true);
        }

        if (File.Exists(filePath))
            File.Move(filePath, $"{filePath}.1", true);

        EnsureOpen();
    }

    public void Dispose()
    {
        lock (sync)
        {
            if (disposed) return;
            disposed = true;
            writer?.Dispose();
            writer = null;
        }
    }
}
