namespace LiteDB.Engine;

// The engine and any wrapper that can wait for a durable commit implement this separately from ILiteEngine.
public interface ILogWait
{
    void WaitForLog();
}

// One writer per active log. Callers never wait on a task scheduled to their own thread pool.
internal sealed class LogWriter
{
    private readonly Func<int> _pending;
    private readonly Action _writeOne;
    private readonly Action _flush;
    private bool _running;
    private bool _closed;
    private long _requested;
    private long _flushed;
    private Exception? _failure;

    public LogWriter(Func<int> pending, Action writeOne, Action flush)
    {
        _pending = pending;
        _writeOne = writeOne;
        _flush = flush;
    }

    public bool HasFailed()
    {
        lock (this) return _failure != null;
    }

    public void ThrowIfFailed()
    {
        lock (this)
        {
            if (_failure != null) throw new IOException("The log could not be flushed.", _failure);
            if (_closed) throw new ObjectDisposedException(nameof(LogWriter));
        }
    }

    public void Run()
    {
        lock (this)
        {
            ThrowIfFailed();
            if (_pending() == 0) return;
            _requested++;
            if (_running)
            {
                Monitor.PulseAll(this);
                return;
            }
            _running = true;
            try
            {
                new Thread(Write) { IsBackground = true, Name = "LiteDB log" }.UnsafeStart();
            }
            catch (Exception error)
            {
                Fail(error);
                throw;
            }
        }
    }

    public void Wait()
    {
        lock (this)
        {
            // A commit calls Run before returning. Its batch may already be draining with
            // pages still in the queue. Do not turn this wait into a request for another batch.
            if (_requested == _flushed) Run();
            var target = _requested;
            while (_flushed < target && _failure == null) Monitor.Wait(this);
            ThrowIfFailed();
        }
    }

    public void Dispose()
    {
        lock (this)
        {
            if (_closed) return;
            Wait();
            _closed = true;
            Monitor.PulseAll(this);
        }
    }

    private void Write()
    {
        try
        {
            while (true)
            {
                long target;
                int pages;
                lock (this)
                {
                    // Keep a thread across bursts. The decision to retire and Run share this lock.
                    while (_requested == _flushed)
                    {
                        if (_closed || (!Monitor.Wait(this, 1000) && _requested == _flushed))
                        {
                            _running = false;
                            return;
                        }
                    }
                    target = _requested;
                    pages = _pending();
                }
                // New commits can schedule a later batch without postponing this flush.
                for (var i = 0; i < pages; i++) _writeOne();
                _flush();
                lock (this)
                {
                    _flushed = target;
                    Monitor.PulseAll(this);
                }
            }
        }
        catch (Exception error)
        {
            Fail(error);
        }
    }

    private void Fail(Exception error)
    {
        lock (this)
        {
            _failure = error;
            _running = false;
            Monitor.PulseAll(this);
        }
    }
}
