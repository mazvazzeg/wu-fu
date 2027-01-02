using System.Text;

namespace WuFu.Native;

// SSH.NET buffers stdout and stderr separately. Each stream has a single reader.
// Read only the buffered bytes, so a quiet channel never blocks the other one.
internal sealed class SshProgressStream(Stream stream, PackageProgress progress)
{
    private readonly byte[] buffer = new byte[8192];
    private readonly StringBuilder line = new();
    private bool discard;

    internal void Drain(bool final = false)
    {
        long available = stream.Length;
        while (available > 0)
        {
            int read = stream.Read(buffer, 0, (int)Math.Min(available, buffer.Length));
            if (read == 0) break;
            available -= read;
            for (int i = 0; i < read; i++)
            {
                byte c = buffer[i];
                if (c is 10 or 13) FinishLine();
                else if (line.Length >= 2048 || c is < 32 or > 126 && c != 9) discard = true;
                else if (!discard) line.Append(c == 9 ? ' ' : (char)c);
            }
        }
        if (final) FinishLine();
    }

    private void FinishLine()
    {
        if (!discard && line.Length != 0) progress.Read(line.ToString());
        line.Clear();
        discard = false;
    }
}
