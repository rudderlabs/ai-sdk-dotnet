namespace RudderStack.AI.OpenAI;

// How a streamed response ended.
internal enum StreamEnd
{
    Completed,
    Cancelled,
    Errored,
}

// What a tee reports a stream to.
internal interface ISseObserver
{
    // The provider's terminal event arrived: closing the stream afterwards completes the call rather than cancels it.
    bool Complete { get; }

    // Each event as it passes; true hides it from the app (the usage chunk this integration asked for).
    bool OnEvent(string? name, string data);

    // The stream ended: once.
    void Finish(StreamEnd end, string? errorType);
}

// The response stream the app's client reads, observed as it is read. Bytes reach the app exactly as the provider sent
// them (a cut or corrupted stream included), except an event the observer hides; the end is reported once: EOF
// completes, an early dispose cancels (unless the terminal event arrived), a failed read fails.
internal sealed class SseTeeStream : Stream
{
    private readonly Stream source;
    private readonly ISseObserver observer;
    private readonly CancellationToken token;
    private readonly bool filtering;
    private readonly byte[] chunk = new byte[8192];
    private readonly MemoryStream line = new();
    private readonly MemoryStream held = new();
    private MemoryStream ready = new();
    private long readPosition;
    private string? eventName;
    private List<string>? data;
    private int scanned;
    // The last line ended with a bare CR: an LF first in the next bytes belongs to it (CRLF split across reads).
    private bool afterCr;
    private bool sourceDone;
    // Whether the first line was parsed: one UTF-8 BOM before it is ignored (the forwarded bytes keep it).
    private bool parsedFirst;
    private bool broken;
    private int ended;

    internal SseTeeStream(Stream source, ISseObserver observer, bool filtering, CancellationToken token)
    {
        this.source = source;
        this.observer = observer;
        this.token = token;
        this.filtering = filtering;
    }

    public override bool CanRead => true;

    public override bool CanSeek => false;

    public override bool CanWrite => false;

    public override long Length => throw new NotSupportedException();

    public override long Position
    {
        get => throw new NotSupportedException();
        set => throw new NotSupportedException();
    }

    public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));

    public override int Read(Span<byte> buffer)
    {
        while (Available == 0 && !sourceDone)
        {
            if (ProcessLine()) continue;
            int n;
            try
            {
                n = source.Read(chunk, 0, chunk.Length);
            }
            catch (Exception ex)
            {
                Fail(ex, CancellationToken.None);
                throw;
            }
            Supply(n);
        }
        return Deliver(buffer);
    }

    public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
        ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        while (Available == 0 && !sourceDone)
        {
            if (ProcessLine()) continue;
            int n;
            try
            {
                n = await source.ReadAsync(chunk.AsMemory(), cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                Fail(ex, cancellationToken);
                throw;
            }
            Supply(n);
        }
        return Deliver(buffer.Span);
    }

    public override void Flush()
    {
    }

    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

    public override void SetLength(long value) => throw new NotSupportedException();

    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

    public override async ValueTask DisposeAsync()
    {
        Settle();
        await source.DisposeAsync().ConfigureAwait(false);
        await base.DisposeAsync().ConfigureAwait(false);
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            Settle();
            source.Dispose();
        }
        base.Dispose(disposing);
    }

    private long Available => ready.Length - readPosition;

    private int Deliver(Span<byte> buffer)
    {
        if (Available == 0) return 0;
        ready.Position = readPosition;
        var n = ready.Read(buffer);
        readPosition += n;
        if (readPosition == ready.Length)
        {
            ready = new MemoryStream();
            readPosition = 0;
        }
        return n;
    }

    // The app closed the stream: it completes when the terminal event was seen, else it was cut short.
    private void Settle() => End(Safe(() => observer.Complete) ? StreamEnd.Completed : StreamEnd.Cancelled, null);

    // A read failed: the app's own cancellation is a cancelled call, a client deadline a timeout.
    private void Fail(Exception error, CancellationToken readToken)
    {
        if (token.IsCancellationRequested || readToken.IsCancellationRequested) End(StreamEnd.Cancelled, null);
        else if (error is OperationCanceledException) End(StreamEnd.Errored, "timeout");
        else End(StreamEnd.Errored, RudderStackAI.ErrorTypeForError(error));
    }

    private void End(StreamEnd end, string? errorType)
    {
        if (Interlocked.Exchange(ref ended, 1) != 0) return;
        Safe(() =>
        {
            observer.Finish(end, errorType);
            return true;
        });
    }

    // Bytes read from the source wait here: a line is observed only when the app is ready for more, so an app that stops
    // reading early has not been shown (or reported) what comes after.
    private void Supply(int n)
    {
        if (n > 0)
        {
            line.Write(chunk, 0, n);
            return;
        }
        sourceDone = true;
        scanned = 0;
        if (line.Length > 0)
        {
            var rest = line.ToArray();
            line.SetLength(0);
            Route(rest);
            Parse(rest);
        }
        // A pending event without its blank line still counts, as a client reads it.
        Dispatch();
        End(StreamEnd.Completed, null);
    }

    // Takes one complete line from what is waiting and routes it; false when no complete line is waiting.
    private bool ProcessLine()
    {
        if (afterCr && line.Length > 0)
        {
            afterCr = false;
            // The LF of a CRLF split across reads: passed on, not a line of its own.
            if (line.GetBuffer()[0] == (byte)'\n')
            {
                Route(Take(1));
                scanned = 0;
                return true;
            }
        }
        var waiting = line.GetBuffer().AsSpan(0, (int)line.Length);
        // Only the bytes added since the last scan: a long line is not rescanned after every read.
        var found = waiting[scanned..].IndexOfAny((byte)'\r', (byte)'\n');
        if (found < 0)
        {
            scanned = waiting.Length;
            return false;
        }
        var end = scanned + found;
        var length = end + 1;
        if (waiting[end] == (byte)'\r')
        {
            // A line ends at CR, LF or CRLF.
            if (length < waiting.Length && waiting[length] == (byte)'\n') length++;
            else if (length == waiting.Length) afterCr = true;
        }
        scanned = 0;
        var complete = Take(length);
        Route(complete);
        Parse(complete);
        return true;
    }

    private byte[] Take(int count)
    {
        var waiting = line.GetBuffer().AsSpan(0, (int)line.Length);
        var taken = waiting[..count].ToArray();
        var remaining = waiting[count..].ToArray();
        line.SetLength(0);
        line.Write(remaining);
        return taken;
    }

    // Without a filter a line goes straight to the app; with one, its event is held until its blank line decides.
    private void Route(byte[] complete)
    {
        if (filtering && !broken) held.Write(complete);
        else ready.Write(complete);
    }

    private void Parse(byte[] complete)
    {
        if (broken) return;
        try
        {
            var text = System.Text.Encoding.UTF8.GetString(complete).TrimEnd('\r', '\n');
            if (!parsedFirst)
            {
                parsedFirst = true;
                if (text.StartsWith('\uFEFF')) text = text[1..];
            }
            if (text.Length == 0)
            {
                Dispatch();
            }
            else if (text.StartsWith("event:", StringComparison.Ordinal))
            {
                eventName = text["event:".Length..].Trim();
            }
            else if (text.StartsWith("data:", StringComparison.Ordinal))
            {
                var value = text["data:".Length..];
                (data ??= []).Add(value.StartsWith(' ') ? value[1..] : value);
            }
        }
        catch (Exception ex)
        {
            Break(ex);
        }
    }

    private void Dispatch()
    {
        if (broken) return;
        var hide = false;
        if (data is not null || eventName is not null)
        {
            var name = eventName;
            var text = data is null ? "" : string.Join('\n', data);
            eventName = null;
            data = null;
            try
            {
                hide = observer.OnEvent(name, text);
            }
            catch (Exception ex)
            {
                Break(ex);
                return;
            }
        }
        if (!filtering) return;
        if (!hide) held.WriteTo(ready);
        held.SetLength(0);
    }

    // The observer failed: the rest of the stream passes through unobserved, and the failure is reported once.
    private void Break(Exception error)
    {
        broken = true;
        held.WriteTo(ready);
        held.SetLength(0);
        ErrorReporter.Report(ErrorKind.Internal, "openai.stream", error);
    }

    private static bool Safe(Func<bool> action)
    {
        try
        {
            return action();
        }
        catch (Exception ex)
        {
            ErrorReporter.Report(ErrorKind.Internal, "openai.stream", ex);
            return false;
        }
    }
}
