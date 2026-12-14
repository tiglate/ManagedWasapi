namespace ManagedWasapi;

/// <summary>Fills a temporary, zeroed span of interleaved left/right float samples on the WASAPI render thread.</summary>
/// <param name="buffer">Two samples per frame, valid only for the duration of the callback.</param>
/// <remarks>Return promptly and avoid allocations, blocking operations, and waiting for other threads.</remarks>
public delegate void AudioRenderCallback(Span<float> buffer);

/// <summary>Renders stereo float PCM on the Windows default multimedia endpoint in shared, event-driven mode.</summary>
/// <remarks>The callback rate is fixed across recovery. A healthy endpoint is retained until the output is reopened.</remarks>
public sealed class WasapiOutput : IDisposable
{
    private enum Command { Stop, Start, Pause, Drain }

    private readonly AudioRenderCallback render;
    private readonly object gate = new();
    private readonly Thread thread;
    private readonly AutoResetEvent wake;
    private readonly AutoResetEvent bufferReady;
    private readonly Func<uint, WaitHandle, IWasapiStream> open;
    private readonly TimeSpan timeout;
    private bool opened;
    private volatile bool closing;
    private bool finished;
    private Command command;
    private long requested;
    private long applied;
    private TaskCompletionSource? pendingStart;
    private long pendingStartVersion;
    private volatile Exception? failure;

    /// <summary>Opens the default multimedia render endpoint without starting callbacks.</summary>
    /// <param name="render">Callback invoked when more stereo PCM is needed.</param>
    /// <param name="sampleRate">Fixed callback rate in frames per second, from 8000 to 384000.</param>
    /// <exception cref="PlatformNotSupportedException">The current OS is not Windows.</exception>
    /// <exception cref="InvalidOperationException">Windows could not open the render stream.</exception>
    /// <exception cref="TimeoutException">The endpoint did not open within ten seconds.</exception>
    public WasapiOutput(AudioRenderCallback render, uint sampleRate = 48000)
        : this(render, sampleRate, WindowsFactory(), TimeSpan.FromSeconds(10))
    {
    }

    internal WasapiOutput(AudioRenderCallback render, uint sampleRate, Func<uint, WaitHandle, IWasapiStream> open, TimeSpan timeout)
    {
        ArgumentNullException.ThrowIfNull(render);
        ArgumentOutOfRangeException.ThrowIfLessThan(sampleRate, 8000u);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(sampleRate, 384000u);
        this.render = render;
        this.open = open;
        this.timeout = timeout;
        SampleRate = sampleRate;
        wake = new AutoResetEvent(false);
        try { bufferReady = new AutoResetEvent(false); }
        catch
        {
            wake.Dispose();
            throw;
        }
        thread = new Thread(Run) { Name = "ManagedWasapi render", IsBackground = true };
        try { thread.Start(); }
        catch
        {
            bufferReady.Dispose();
            wake.Dispose();
            throw;
        }

        lock (gate)
        {
            if (!WaitFor(() => opened || finished))
            {
                SignalClose();
                throw new TimeoutException("The WASAPI endpoint did not open in time.");
            }
            if (!opened) ThrowFailure();
        }
    }

    /// <summary>Gets the fixed callback rate in stereo frames per second.</summary>
    public uint SampleRate { get; }

    /// <summary>Gets the terminal render or device failure, if any. The output cannot restart after a terminal failure.</summary>
    public Exception? Failure => failure;

    /// <summary>Starts callbacks. Multiple start requests are safe, and a later transport request can supersede this one.</summary>
    /// <remarks>During endpoint recovery the request may return before audio resumes.</remarks>
    /// <exception cref="TimeoutException">The render worker did not acknowledge the request in ten seconds.</exception>
    public void Start() => Request(Command.Start);

    // Engine startup can await acknowledgment without blocking a thread-pool thread in Start.
    internal Task StartAsync()
    {
        lock (gate)
        {
            CheckRequest();
            long version = Post(Command.Start);
            if (applied >= version) return Task.CompletedTask;
            pendingStartVersion = version;
            return (pendingStart ??= new(TaskCreationOptions.RunContinuationsAsynchronously)).Task;
        }
    }

    /// <summary>Stops callbacks and discards queued device audio.</summary>
    /// <remarks>After this returns on another thread, the callback has exited unless a later start superseded the stop.
    /// On the render thread this only posts the request. A timeout means the request is still pending.</remarks>
    /// <exception cref="TimeoutException">The render worker did not acknowledge the request in ten seconds.</exception>
    public void Stop() => Request(Command.Stop);

    /// <summary>Stops requesting samples and allows queued device audio to play before stopping.</summary>
    /// <remarks>The device drain is bounded. On the render thread this only posts the request.</remarks>
    /// <exception cref="TimeoutException">The render worker did not acknowledge the request in ten seconds.</exception>
    public void Drain() => Request(Command.Drain);

    internal void Pause() => Request(Command.Pause);

    /// <summary>Requests shutdown and waits up to ten seconds off the render thread for native cleanup.</summary>
    /// <remarks>A blocked native call or callback can delay cleanup beyond this deadline. The render thread retains
    /// ownership of all native resources until it can exit. Calling from the callback does not wait.</remarks>
    public void Dispose()
    {
        lock (gate)
        {
            SignalClose();
            if (Thread.CurrentThread != thread) WaitFor(() => finished);
        }
    }

    internal void RequestShutdown()
    {
        lock (gate) SignalClose();
    }

    private static Func<uint, WaitHandle, IWasapiStream> WindowsFactory() =>
        OperatingSystem.IsWindows() ? NativeWasapiStream.Open
            : throw new PlatformNotSupportedException("WASAPI playback requires Windows.");

    private void SignalClose()
    {
        if (closing || finished) return;
        closing = true;
        pendingStart?.TrySetException(new ObjectDisposedException(nameof(WasapiOutput)));
        pendingStart = null;
        wake.Set();
        Monitor.PulseAll(gate);
    }

    private bool WaitFor(Func<bool> condition)
    {
        long deadline = Environment.TickCount64 + (long)timeout.TotalMilliseconds;
        while (!condition())
        {
            long remaining = deadline - Environment.TickCount64;
            if (remaining <= 0) return false;
            Monitor.Wait(gate, TimeSpan.FromMilliseconds(remaining));
        }
        return true;
    }

    private void ThrowFailure()
    {
        if (failure is { } error) throw new InvalidOperationException(error.Message, error);
    }

    private void Request(Command next)
    {
        lock (gate)
        {
            CheckRequest();
            long version = Post(next);
            if (Thread.CurrentThread == thread) return;
            if (!WaitFor(() => applied >= version || closing || finished || failure is not null))
                throw new TimeoutException("The WASAPI transport request is still pending.");
            ThrowFailure();
            if (closing && applied < version)
                throw new ObjectDisposedException(nameof(WasapiOutput));
        }
    }

    private void CheckRequest()
    {
        ObjectDisposedException.ThrowIf(closing, this);
        ThrowFailure();
        ObjectDisposedException.ThrowIf(finished, this);
    }

    private long Post(Command next)
    {
        if (command == next) return requested;
        command = next;
        long version = Interlocked.Increment(ref requested);
        wake.Set();
        return version;
    }

    private void Run()
    {
        IWasapiStream? stream = null;
        try
        {
            stream = open(SampleRate, bufferReady);
            lock (gate)
            {
                opened = true;
                Monitor.PulseAll(gate);
            }
            RunTransport(ref stream);
        }
        catch (Exception error)
        {
            lock (gate)
            {
                failure = error;
                pendingStart?.TrySetException(new InvalidOperationException(error.Message, error));
                pendingStart = null;
                Monitor.PulseAll(gate);
            }
        }
        finally
        {
            try { stream?.Dispose(); }
            catch (Exception error) { failure ??= error; }
            lock (gate)
            {
                wake.Dispose();
                bufferReady.Dispose();
                finished = true;
                Monitor.PulseAll(gate);
            }
        }
    }

    private void RunTransport(ref IWasapiStream? stream)
    {
        WaitHandle[] runningEvents = [wake, bufferReady];
        bool running = false;
        int retries = 0;
        while (true)
        {
            Command next;
            long version;
            lock (gate)
            {
                if (closing) return;
                next = command;
                version = requested;
            }

            try
            {
                if (next == Command.Start)
                {
                    stream ??= open(SampleRate, bufferReady);
                    if (MayRender(version))
                    {
                        RenderPacket(stream, version);
                        if (!running && MayRender(version))
                        {
                            bufferReady.Reset();
                            stream.Start();
                            running = true;
                        }
                        if (running) retries = 0;
                    }
                }
                else if (stream is not null && applied < version)
                {
                    if (running && next == Command.Drain) DrainStream(stream, version);
                    if (running) stream.Stop();
                    running = false;
                    if (next != Command.Pause) stream.Reset();
                }
            }
            catch (WasapiException error) when (error.Retryable && retries++ < 10)
            {
                IWasapiStream? lost = stream;
                stream = null;
                running = false;
                lost?.Dispose();
            }

            lock (gate)
            {
                applied = version;
                if (pendingStart is not null && applied >= pendingStartVersion)
                {
                    pendingStart.TrySetResult();
                    pendingStart = null;
                }
                Monitor.PulseAll(gate);
                if (closing) return;
                if (requested != version) continue;
            }

            if (running) WaitHandle.WaitAny(runningEvents, 2000);
            else if (next == Command.Start && stream is null) wake.WaitOne(500);
            else wake.WaitOne();
        }
    }

    private bool MayRender(long version) => !closing && Volatile.Read(ref requested) == version;

    private void DrainStream(IWasapiStream stream, long version)
    {
        long budget = Math.Min(2000, stream.Capacity * 1000L / SampleRate + 100);
        long deadline = Environment.TickCount64 + budget;
        while (MayRender(version) && stream.Padding != 0 && Environment.TickCount64 < deadline)
            wake.WaitOne(5);
    }

    private unsafe void RenderPacket(IWasapiStream stream, long version)
    {
        uint padding = stream.Padding;
        if (padding > stream.Capacity) throw new InvalidDataException("WASAPI padding exceeds buffer capacity.");
        uint frames = stream.Capacity - padding;
        if (frames == 0) return;
        int samples = checked((int)frames * 2);
        if (samples > int.MaxValue / sizeof(float)) throw new InvalidDataException("The WASAPI buffer is too large.");

        nint data = stream.Acquire(frames);
        bool silent = true;
        try
        {
            if (data == 0) throw new InvalidDataException("WASAPI returned a null render buffer.");
            if (MayRender(version))
            {
                Span<float> buffer = new((void*)data, samples);
                buffer.Clear();
                render(buffer);
                silent = false;
            }
        }
        catch (Exception error)
        {
            try { stream.Release(frames, silent: true); }
            catch (Exception releaseError)
            {
                throw new InvalidOperationException("The render callback or buffer failed, and the packet could not be released.",
                    new AggregateException(error, releaseError));
            }
            throw new InvalidOperationException("The render callback or buffer failed.", error);
        }
        stream.Release(frames, silent);
    }
}

internal interface IWasapiStream : IDisposable
{
    uint Capacity { get; }
    uint Padding { get; }
    nint Acquire(uint frames);
    void Release(uint frames, bool silent);
    void Start();
    void Stop();
    void Reset();
}

internal sealed class WasapiException : InvalidOperationException
{
    internal WasapiException(string operation, int result)
        : base($"Windows could not {operation} (0x{result:X8}).") => HResult = result;

    internal bool Retryable => HResult is unchecked((int)0x88890004) // DEVICE_INVALIDATED
        or unchecked((int)0x88890026) // RESOURCES_INVALIDATED
        or unchecked((int)0x88890010) // SERVICE_NOT_RUNNING
        or unchecked((int)0x80070490) // No default endpoint
        or unchecked((int)0x800706BA) // RPC server unavailable
        or unchecked((int)0x80010108); // RPC disconnected
}
