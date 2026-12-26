namespace Ditto.Core.Services;

public static class ProcessLogPump
{
    public static async Task PumpStreamsAsync(
        TextReader stdout,
        TextReader stderr,
        TextWriter? writer,
        Action<string>? onLine = null,
        Action<IOException>? onWriteError = null,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(stdout);
        ArgumentNullException.ThrowIfNull(stderr);

        using var writeLock = new SemaphoreSlim(1, 1);
        var writeFailed = false;

        async Task PumpSingleAsync(TextReader reader)
        {
            while (await reader.ReadLineAsync(ct) is { } line)
            {
                if (writer is not null && !Volatile.Read(ref writeFailed))
                {
                    await writeLock.WaitAsync(ct);
                    try
                    {
                        if (!writeFailed)
                        {
                            await writer.WriteLineAsync(line.AsMemory(), ct);
                        }
                    }
                    catch (IOException ex)
                    {
                        if (!writeFailed)
                        {
                            Volatile.Write(ref writeFailed, true);
                            onWriteError?.Invoke(ex);
                        }
                    }
                    finally
                    {
                        writeLock.Release();
                    }
                }

                onLine?.Invoke(line);
            }
        }

        await Task.WhenAll(PumpSingleAsync(stdout), PumpSingleAsync(stderr));
    }
}
