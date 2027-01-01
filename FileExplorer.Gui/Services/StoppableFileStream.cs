using System;
using System.IO;
using System.Threading;

namespace FileExplorer.Gui.Services;

// Reports the end of the file once it is stopped. Image decoders read from native code, where an exception would crash the app.
public sealed class StoppableFileStream(string path, CancellationToken token)
    : FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read)
{
    private const int ChunkSize = 128 * 1024;

    public override int Read(byte[] buffer, int offset, int count)
    {
        // Decoders ask for the whole file at once, which can take long on a network share.
        int total = 0;
        while (total < count && !token.IsCancellationRequested)
        {
            int read = base.Read(buffer, offset + total, Math.Min(count - total, ChunkSize));
            if (read == 0)
            {
                break;
            }

            total += read;
        }

        return total;
    }

    public override int Read(Span<byte> buffer)
    {
        byte[] bytes = new byte[Math.Min(buffer.Length, ChunkSize)];
        int read = Read(bytes, 0, bytes.Length);
        bytes.AsSpan(0, read).CopyTo(buffer);
        return read;
    }

    public override int ReadByte()
    {
        return token.IsCancellationRequested ? -1 : base.ReadByte();
    }

    public override void CopyTo(Stream destination, int bufferSize)
    {
        byte[] buffer = new byte[ChunkSize];
        int read;
        while ((read = Read(buffer, 0, buffer.Length)) > 0)
        {
            destination.Write(buffer, 0, read);
        }
    }
}
