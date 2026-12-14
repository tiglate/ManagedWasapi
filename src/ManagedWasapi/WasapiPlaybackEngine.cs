namespace ManagedWasapi;

/// <summary>
/// Plays caller-provided PCM through an WASAPI playback device with transport controls and audio processing.
/// </summary>
public sealed class WasapiPlaybackEngine : IDisposable
{
    private static readonly TimeSpan StartTimeout = TimeSpan.FromSeconds(15);
    private static readonly TimeSpan PlaybackPollInterval = TimeSpan.FromMilliseconds(20);
    private static readonly TimeSpan ProducerShutdownTimeout = TimeSpan.FromSeconds(2);
    private const int PositionIntervalMilliseconds = 200;

    private readonly object gate = new();
    private readonly object stateLock = new();
    private readonly Func<AudioRenderCallback, WasapiOutput> outputFactory;
    private readonly uint sampleRate;
    private readonly Queue<PlaybackSnapshot> notifications = new();
    private bool notifying;
    private StartRequest? openingRequest;
    private sealed class StartRequest(CancellationToken caller)
    {
        internal readonly CancellationTokenSource Cancellation = CancellationTokenSource.CreateLinkedTokenSource(caller);
        internal Task Canceling = Task.CompletedTask;
        internal WasapiOutput? PendingOutput;
    }

    private sealed class RenderSession(double balance, float gain)
    {
        internal volatile DecodePipeline? Pipeline;
        internal volatile EqualizerProcessor? Equalizer;
        internal readonly SpectrumAnalyzer Spectrum = new();
        internal readonly BalanceProcessor Balance = new(balance);
        internal volatile object? End;
        internal float Gain = gain;
    }
    private readonly Timer playbackTimer;
    private PlaybackSnapshot snapshot = new(PlaybackStatus.Stopped, null, TimeSpan.Zero, 0.8, false);
    private double playbackRate = 1.0;
    private EqualizerSettings equalizer = EqualizerSettings.Flat;
    private double balance;
    private bool spectrumEnabled;
    private WasapiOutput? output;
    private DecodePipeline? pipeline;
    private RenderSession? renderSession;
    private TimeSpan pendingStart;
    private long generation;
    private bool opening;
    private long lastPositionUpdate;
    private volatile float targetGain = 0.8f;
    private bool disposed;

    /// <summary>Creates a playback engine. The first play request opens the default multimedia endpoint.</summary>
    /// <param name="sampleRate">Fixed PCM rate in stereo frames per second, from 8000 to 384000.</param>
    /// <exception cref="PlatformNotSupportedException">The current OS is not Windows.</exception>
    public WasapiPlaybackEngine(uint sampleRate = 48000)
        : this(sampleRate, render => new WasapiOutput(render, sampleRate))
    {
        if (!OperatingSystem.IsWindows())
        {
            playbackTimer.Dispose();
            throw new PlatformNotSupportedException("WASAPI playback requires Windows.");
        }
    }

    internal WasapiPlaybackEngine(uint sampleRate, Func<AudioRenderCallback, WasapiOutput> outputFactory)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(sampleRate, 8000u);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(sampleRate, 384000u);
        this.sampleRate = sampleRate;
        this.outputFactory = outputFactory;
        playbackTimer = new Timer(_ => PollPlayback(), null, Timeout.Infinite, Timeout.Infinite);
    }

    /// <summary>Gets the fixed PCM rate in frames per second supplied to all source factories.</summary>
    public uint SampleRate => sampleRate;
    /// <summary>Gets the current transport state, source position, volume, and any playback error.</summary>
    public PlaybackSnapshot Snapshot
    {
        get
        {
            lock (stateLock) return snapshot;
        }
    }

    /// <summary>Raised when the playback snapshot changes, including periodic position updates.</summary>
    /// <remarks>Handlers run in publication order on a thread-pool thread. Marshal UI work to the
    /// UI thread and return promptly.</remarks>
    public event EventHandler<PlaybackSnapshot>? StateChanged;

    /// <summary>Stops current playback and selects a track without opening its PCM source.</summary>
    /// <param name="track">The track to load.</param>
    /// <param name="cancellationToken">Cancels the request before it is processed.</param>
    /// <returns>A task that completes when the track is selected.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="track"/> is null.</exception>
    /// <exception cref="ObjectDisposedException">The engine has been disposed.</exception>
    /// <exception cref="OperationCanceledException">The request was canceled.</exception>
    public Task LoadAsync(PlaybackTrack track, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(track);
        cancellationToken.ThrowIfCancellationRequested();
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            ReleasePipeline();
            pendingStart = TimeSpan.Zero;
            Publish(current => current with { Status = PlaybackStatus.Stopped, Track = track, Position = TimeSpan.Zero, Error = null, ErrorDetails = null });
        }
        return Task.CompletedTask;
    }

    /// <summary>Starts the loaded track or resumes paused playback.</summary>
    /// <param name="cancellationToken">Cancels opening and buffering the source.</param>
    /// <returns>A task that completes once playback starts or the request is superseded. A pause,
    /// stop, load, or newer play request can supersede a pending start.</returns>
    /// <exception cref="InvalidOperationException">No track is loaded, or the WASAPI device or source could not start.</exception>
    /// <exception cref="ObjectDisposedException">The engine has been disposed.</exception>
    /// <exception cref="OperationCanceledException">The request was canceled.</exception>
    public async Task PlayAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        PlaybackTrack track;
        long mine;
        TimeSpan start;
        double speed;
        StartRequest request;
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            track = Snapshot.Track ?? throw new InvalidOperationException("Load a track before starting playback.");
            if (Snapshot.Status == PlaybackStatus.Playing) return;
            if (pipeline is not null)
            {
                try { StartPlayback(); }
                catch (Exception exception)
                {
                    pendingStart = ClampPosition(pipeline.Position, track);
                    throw ReportStartFailure(exception);
                }
                Publish(current => current with { Status = PlaybackStatus.Playing, Error = null, ErrorDetails = null });
                return;
            }
            CancelOpening();
            mine = ++generation;
            opening = true;
            openingRequest = request = new StartRequest(cancellationToken);
            start = pendingStart;
            speed = playbackRate;
        }

        IPcmSource? source = null;
        DecodePipeline? opened = null;
        WasapiOutput? device = null;
        Task<IPcmSource>? factory = null;
        Task? startDevice = null;
        long deadline = Environment.TickCount64 + (long)StartTimeout.TotalMilliseconds;
        TimeSpan Remaining() => TimeSpan.FromMilliseconds(Math.Max(0, deadline - Environment.TickCount64));

        try
        {
            CancellationToken token = request.Cancellation.Token;
            factory = Task.Run(async () => await track.OpenSource(sampleRate, token).ConfigureAwait(false));
            source = await TakeWhileCurrentAsync(factory, Remaining(), token).ConfigureAwait(false);
            opened = new DecodePipeline(source, sampleRate, DecodePipeline.FrameAt(start, sampleRate), speed);
            source = null;
            await opened.WaitUntilReadyAsync(Remaining(), token).ConfigureAwait(false);

            RenderSession session = new(Balance, targetGain);
            device = await TakeWhileCurrentAsync(Task.Run(() => outputFactory(buffer => Render(session, buffer))),
                Remaining(), token).ConfigureAwait(false);
            lock (gate)
            {
                if (disposed || mine != generation) return;
                token.ThrowIfCancellationRequested();
                request.PendingOutput = device;
            }
            // Start the device before publishing the source. It renders silence while the request is pending.
            startDevice = device.StartAsync();
            await startDevice.WaitAsync(Remaining(), token).ConfigureAwait(false);

            lock (gate)
            {
                if (disposed || mine != generation) return;
                token.ThrowIfCancellationRequested();
                if (start != pendingStart || speed != playbackRate)
                    opened.SetStart(pendingStart, playbackRate);

                renderSession = session;
                ResetProcessing();
                request.PendingOutput = null;
                output = device;
                device = null;
                pipeline = opened;
                session.Pipeline = opened;
                opened = null;
                SchedulePoll();
                start = pendingStart;
                pendingStart = TimeSpan.Zero;
                opening = false;
                Publish(current => current with { Status = PlaybackStatus.Playing, Position = start, Error = null, ErrorDetails = null });
            }
        }
        catch (Exception error)
        {
            lock (gate)
            {
                if (disposed || mine != generation) return;
                cancellationToken.ThrowIfCancellationRequested();
                throw ReportStartFailure(error);
            }
        }
        finally
        {
            lock (gate)
            {
                if (ReferenceEquals(openingRequest, request))
                {
                    if (opening) CancelOpening();
                    else openingRequest = null;
                    opening = false;
                }
            }
            device?.RequestShutdown();
            opened?.Dispose();
            DisposeAbandoned(source);
            _ = RetireRequestAsync(request, factory);
            if (startDevice is not null) _ = ObserveAbandonedStartAsync(startDevice);
        }
    }

    private static async Task ObserveAbandonedStartAsync(Task start)
    {
        try { await start.ConfigureAwait(false); }
        catch (Exception) { /* The request has already reported its result. */ }
    }

    private static async Task RetireRequestAsync(StartRequest request, Task? factory)
    {
        try
        {
            if (factory is not null) await factory.ConfigureAwait(false);
        }
        catch (Exception) { /* The start request or its abandonment handler observes factory failures. */ }

        try { await request.Canceling.ConfigureAwait(false); }
        catch (Exception) { /* Consumer cancellation registrations cannot interrupt cleanup. */ }
        request.Cancellation.Dispose();
    }
    private static async Task<T> TakeWhileCurrentAsync<T>(Task<T> operation, TimeSpan timeout, CancellationToken token) where T : IDisposable
    {
        try { return await operation.WaitAsync(timeout, token).ConfigureAwait(false); }
        catch (Exception error) when (error is TimeoutException || (error is OperationCanceledException && token.IsCancellationRequested))
        {
            _ = DisposeWhenCompleteAsync(operation);
            throw;
        }
    }

    private static async Task DisposeWhenCompleteAsync<T>(Task<T> operation) where T : IDisposable
    {
        try { DisposeAbandoned(await operation.ConfigureAwait(false)); }
        catch (Exception) { /* A superseded operation's failure cannot affect the current track. */ }
    }

    private static void DisposeAbandoned(IDisposable? resource)
    {
        try { resource?.Dispose(); }
        catch (Exception) { /* Abandoned resource cleanup must not replace the transport result. */ }
    }

    private void CancelOpening()
    {
        // Run arbitrary token registrations outside the transport lock.
        if (openingRequest is { } previous)
        {
            openingRequest = null;
            previous.PendingOutput?.RequestShutdown();
            previous.Canceling = previous.Cancellation.CancelAsync();
        }
    }
    /// <summary>Pauses playback, or supersedes a pending start while retaining the requested position.</summary>
    /// <param name="cancellationToken">Cancels the request before it is processed.</param>
    /// <returns>A task that completes after the pause request is processed.</returns>
    /// <exception cref="ObjectDisposedException">The engine has been disposed.</exception>
    /// <exception cref="OperationCanceledException">The request was canceled.</exception>
    public Task PauseAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            if (opening)
            {
                ReleasePipeline();
                Publish(current => current with { Status = PlaybackStatus.Paused, Position = pendingStart });
            }
            else if (pipeline is not null && Snapshot.Status == PlaybackStatus.Playing)
            {
                try { output?.Pause(); }
                catch (Exception error)
                {
                    pendingStart = ClampPosition(pipeline.Position, Snapshot.Track);
                    throw ReportStartFailure(error);
                }
                playbackTimer.Change(Timeout.Infinite, Timeout.Infinite);
                TimeSpan position = pipeline.Position;
                Publish(current => current with { Status = PlaybackStatus.Paused, Position = ClampPosition(position, current.Track) });
            }
        }
        return Task.CompletedTask;
    }

    /// <summary>Stops playback, releases the source and WASAPI device, and resets the loaded track to its beginning.</summary>
    /// <param name="cancellationToken">Cancels the request before it is processed.</param>
    /// <returns>A task that completes after the transport stops. The source is disposed when its producer exits.</returns>
    /// <exception cref="ObjectDisposedException">The engine has been disposed.</exception>
    /// <exception cref="OperationCanceledException">The request was canceled.</exception>
    public Task StopAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            ReleasePipeline();
            pendingStart = TimeSpan.Zero;
            Publish(current => current with { Status = PlaybackStatus.Stopped, Position = TimeSpan.Zero, Error = null, ErrorDetails = null });
        }
        return Task.CompletedTask;
    }

    /// <summary>Requests a position on the loaded track, within its duration when known.</summary>
    /// <param name="position">The source position relative to the start of the track.</param>
    /// <param name="cancellationToken">Cancels the request before it is processed.</param>
    /// <returns>A task that completes when the request is accepted. The producer seeks asynchronously.</returns>
    /// <remarks>Exact seeking requires a source that supports <see cref="IPcmSource.Seek(long, CancellationToken)"/>.</remarks>
    /// <exception cref="ObjectDisposedException">The engine has been disposed.</exception>
    /// <exception cref="InvalidOperationException">Restarting the WASAPI device after flushing queued audio failed.</exception>
    /// <exception cref="OperationCanceledException">The request was canceled.</exception>
    public Task SeekAsync(TimeSpan position, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            if (Snapshot.Track is not { } track) return Task.CompletedTask;
            TimeSpan clamped = ClampPosition(position, track);
            if (pipeline is { } active)
            {
                bool playing = Snapshot.Status == PlaybackStatus.Playing;
                try
                {
                    output?.Stop();
                    ResetProcessing();
                    active.Seek(clamped);
                    if (playing) StartPlayback();
                }
                catch (Exception error)
                {
                    pendingStart = clamped;
                    throw ReportStartFailure(error);
                }
            }
            else
            {
                pendingStart = clamped;
            }
            Publish(current => current with { Position = clamped });
        }
        return Task.CompletedTask;
    }

    /// <summary>Sets the playback gain and keeps it for subsequent tracks.</summary>
    /// <param name="volume">Linear gain. Finite values are clamped to the range 0 to 1.</param>
    /// <param name="cancellationToken">Cancels the request before it is processed.</param>
    /// <returns>A task that completes when the gain is stored.</returns>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="volume"/> is not finite.</exception>
    /// <exception cref="ObjectDisposedException">The engine has been disposed.</exception>
    /// <exception cref="OperationCanceledException">The request was canceled.</exception>
    public Task SetVolumeAsync(double volume, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!double.IsFinite(volume)) throw new ArgumentOutOfRangeException(nameof(volume), "Volume must be finite.");
        double clamped = Math.Clamp(volume, 0, 1);
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            Publish(current => current with { Volume = clamped });
            targetGain = Snapshot.IsMuted ? 0f : (float)clamped;
        }
        return Task.CompletedTask;
    }

    /// <summary>Mutes or unmutes output while retaining the volume setting.</summary>
    /// <param name="isMuted"><see langword="true"/> to mute output.</param>
    /// <param name="cancellationToken">Cancels the request before it is processed.</param>
    /// <returns>A task that completes when the mute setting is stored.</returns>
    /// <exception cref="ObjectDisposedException">The engine has been disposed.</exception>
    /// <exception cref="OperationCanceledException">The request was canceled.</exception>
    public Task SetMutedAsync(bool isMuted, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            Publish(current => current with { IsMuted = isMuted });
            targetGain = isMuted ? 0f : (float)Snapshot.Volume;
        }
        return Task.CompletedTask;
    }

    /// <summary>Stops playback and releases the WASAPI device and playback resources.</summary>
    /// <remarks>Waits up to two seconds for an active producer after requesting cancellation.
    /// A producer blocked in a source operation keeps ownership until that operation returns.</remarks>
    public void Dispose()
    {
        DecodePipeline? active;
        lock (gate)
        {
            if (disposed) return;
            disposed = true;
            active = pipeline;
            ReleasePipeline();
            playbackTimer.Dispose();
            notifications.Clear();
        }
        active?.WaitForExit(ProducerShutdownTimeout);
    }

    /// <summary>Gets the playback speed multiplier.</summary>
    public double Rate
    {
        get
        {
            lock (gate) return playbackRate;
        }
    }

    /// <summary>Changes playback speed using pitch-preserving time stretching.</summary>
    /// <param name="rate">A speed multiplier from 0.5 to 4, inclusive.</param>
    /// <param name="cancellationToken">Cancels the request before it is processed.</param>
    /// <returns>A task that completes when the speed is stored and any active producer is notified.</returns>
    /// <remarks>A seekable source is needed for a continuous transition from the current position.</remarks>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="rate"/> is outside the supported range or is not finite.</exception>
    /// <exception cref="ObjectDisposedException">The engine has been disposed.</exception>
    /// <exception cref="InvalidOperationException">Restarting the WASAPI device after flushing queued audio failed.</exception>
    /// <exception cref="OperationCanceledException">The request was canceled.</exception>
    public Task SetRateAsync(double rate, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!double.IsFinite(rate) || rate is < 0.5 or > 4)
            throw new ArgumentOutOfRangeException(nameof(rate), "Playback speed must be between 0.5x and 4x.");
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            if (playbackRate == rate) return Task.CompletedTask;
            playbackRate = rate;
            if (pipeline is { } active)
            {
                bool playing = Snapshot.Status == PlaybackStatus.Playing;
                try
                {
                    output?.Stop();
                    ResetProcessing();
                    active.SetRate(rate);
                    if (playing) StartPlayback();
                }
                catch (Exception error)
                {
                    pendingStart = ClampPosition(active.Position, Snapshot.Track);
                    throw ReportStartFailure(error);
                }
            }
        }
        return Task.CompletedTask;
    }

    /// <summary>Gets the normalized equalizer settings.</summary>
    public EqualizerSettings Equalizer
    {
        get
        {
            lock (gate) return equalizer;
        }
    }

    /// <summary>Gets a value indicating whether the engine supports spectrum analysis.</summary>
    public bool IsSpectrumAvailable => true;

    /// <summary>Enables or disables collection of samples for spectrum analysis.</summary>
    /// <param name="enabled"><see langword="true"/> to start collecting samples.</param>
    public void SetSpectrumEnabled(bool enabled)
    {
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            spectrumEnabled = enabled;
            if (renderSession is { } session) session.Spectrum.Enabled = enabled;
        }
    }

    /// <summary>Reads the latest spectrum after equalization and before balance, volume, and mute.</summary>
    /// <param name="bands">The destination for up to 512 logarithmically spaced bands, ordered from low to high.
    /// Each output value is normalized from 0 to 1.</param>
    /// <returns><see langword="true"/> when fresh spectrum data was written. Otherwise, the destination is cleared.</returns>
    /// <exception cref="ArgumentOutOfRangeException">The destination is longer than 512 elements.</exception>
    public bool TryReadSpectrum(Span<float> bands)
    {
        ArgumentOutOfRangeException.ThrowIfGreaterThan(bands.Length, 512);
        lock (gate)
        {
            if (renderSession is { } session) return session.Spectrum.Read(bands);
            bands.Clear();
            return false;
        }
    }

    /// <summary>Gets stereo balance from -1 (left) to 1 (right), with 0 centered.</summary>
    public double Balance => Volatile.Read(ref balance);

    /// <summary>Changes the left-to-right balance by attenuating the opposite channel.</summary>
    /// <param name="balance">A value clamped to -1 through 1. Non-finite values select center.</param>
    /// <param name="cancellationToken">Cancels the request before it is processed.</param>
    /// <returns>A task that completes when the balance is stored.</returns>
    /// <exception cref="ObjectDisposedException">The engine has been disposed.</exception>
    /// <exception cref="OperationCanceledException">The request was canceled.</exception>
    public Task SetBalanceAsync(double balance, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            Volatile.Write(ref this.balance, BalanceProcessor.Clamp(balance));
            renderSession?.Balance.Set(this.balance);
        }
        return Task.CompletedTask;
    }

    /// <summary>Applies a normalized ten-band equalizer curve and preamp setting.</summary>
    /// <param name="settings">The settings to apply to current and subsequent playback.</param>
    /// <param name="cancellationToken">Cancels the request before it is processed.</param>
    /// <returns>A task that completes when the settings are stored.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="settings"/> is null.</exception>
    /// <exception cref="ObjectDisposedException">The engine has been disposed.</exception>
    /// <exception cref="OperationCanceledException">The request was canceled.</exception>
    public Task SetEqualizerAsync(EqualizerSettings settings, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(settings);
        cancellationToken.ThrowIfCancellationRequested();
        EqualizerSettings normalized = settings.Normalized();
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            cancellationToken.ThrowIfCancellationRequested();
            equalizer = normalized;
            renderSession?.Equalizer?.Set(equalizer);
        }
        return Task.CompletedTask;
    }

    private void ResetProcessing()
    {
        RenderSession session = renderSession!;
        session.End = null;
        EqualizerProcessor processor = new(sampleRate);
        processor.Set(equalizer);
        session.Spectrum.SampleRate = sampleRate;
        session.Spectrum.Enabled = spectrumEnabled;
        session.Spectrum.Reset();
        session.Balance.Set(balance);
        session.Equalizer = processor;
    }

    private void ReleasePipeline()
    {
        generation++;
        CancelOpening();
        opening = false;
        playbackTimer.Change(Timeout.Infinite, Timeout.Infinite);
        if (renderSession is { } session) session.Pipeline = null;
        renderSession = null;
        pipeline?.Dispose();
        pipeline = null;
        output?.Dispose();
        output = null;
    }

    private void StartPlayback()
    {
        output!.Start();
        SchedulePoll();
    }

    private void SchedulePoll()
    {
        lastPositionUpdate = Environment.TickCount64;
        playbackTimer.Change(PlaybackPollInterval, PlaybackPollInterval);
    }
    private InvalidOperationException ReportStartFailure(Exception error)
    {
        string message = error is NotSupportedException or InvalidOperationException ? error.Message
            : $"The WASAPI player could not play this track: {error.Message}";
        ReleasePipeline();
        Publish(current => current with { Status = PlaybackStatus.Faulted, Error = message, ErrorDetails = error.ToString() });
        return new InvalidOperationException(message, error);
    }

    // Runs on the WASAPI render thread: copy and process PCM, then publish the end of this decode epoch.
    private void Render(RenderSession session, Span<float> buffer)
    {
        DecodePipeline? active = session.Pipeline;
        if (active is null)
        {
            buffer.Clear();
            return;
        }

        object? end = active.Render(buffer);
        session.Equalizer?.Process(buffer);
        session.Spectrum.Write(buffer);
        session.Balance.Process(buffer);

        float from = session.Gain, to = targetGain;
        if (from == to)
        {
            if (to != 1f)
            {
                for (int i = 0; i < buffer.Length; i++) buffer[i] *= to;
            }
        }
        else
        {
            int frames = buffer.Length / AudioChannels.Channels;
            for (int frame = 0; frame < frames; frame++)
            {
                float gain = from + ((to - from) * (frame + 1) / frames);
                buffer[frame * 2] *= gain;
                buffer[(frame * 2) + 1] *= gain;
            }
            session.Gain = to;
        }
        session.End = end;
    }

    private void PollPlayback()
    {
        // Timer callbacks can overlap. A later poll can handle anything this poll skips.
        if (!Monitor.TryEnter(gate)) return;
        try
        {
            if (pipeline is not { } active || output is not { } deviceOutput || Snapshot.Status != PlaybackStatus.Playing)
                return;

            if (deviceOutput.Failure is { } outputFailure)
            {
                ReportPlaybackFailure(outputFailure, "The WASAPI player failed");
                return;
            }

            if (active.IsFinished(renderSession?.End))
            {
                deviceOutput.Drain();
                if (active.Failure is { } sourceFailure)
                {
                    ReportPlaybackFailure(sourceFailure, "The WASAPI player could not continue this track");
                    return;
                }

                TimeSpan position = active.Position;
                ReleasePipeline();
                Publish(current => current with { Status = PlaybackStatus.Ended, Position = ClampPosition(position, current.Track) });
                return;
            }
            long now = Environment.TickCount64;
            if (now - lastPositionUpdate < PositionIntervalMilliseconds) return;
            lastPositionUpdate = now;
            Publish(current => current with { Position = ClampPosition(active.Position, current.Track) });
        }
        catch (Exception exception)
        {
            if (disposed) return;
            try
            {
                ReportPlaybackFailure(exception, "The WASAPI player failed while updating playback");
            }
            catch (Exception)
            {
                // Nothing more can be done from here; the original failure was the one that mattered.
            }
        }
        finally
        {
            Monitor.Exit(gate);
        }
    }

    private void ReportPlaybackFailure(Exception error, string message)
    {
        ReleasePipeline();
        Publish(current => current with { Status = PlaybackStatus.Faulted, Error = $"{message}: {error.Message}", ErrorDetails = error.ToString() });
    }

    private static TimeSpan ClampPosition(TimeSpan position, PlaybackTrack? track) =>
        position < TimeSpan.Zero ? TimeSpan.Zero
            : track?.Duration is { } duration && position > duration ? duration : position;

    private void Publish(Func<PlaybackSnapshot, PlaybackSnapshot> update)
    {
        PlaybackSnapshot next;
        lock (stateLock)
        {
            PlaybackSnapshot updated = update(snapshot);
            if (updated == snapshot) return;
            snapshot = next = updated;
        }
        if (StateChanged is null) return;
        notifications.Enqueue(next);
        if (notifying) return;
        notifying = true;
        ThreadPool.QueueUserWorkItem(_ => Notify());
    }

    private void Notify()
    {
        while (true)
        {
            PlaybackSnapshot next;
            EventHandler<PlaybackSnapshot>? handlers;
            lock (gate)
            {
                if (!notifications.TryDequeue(out next!))
                {
                    notifying = false;
                    return;
                }
                handlers = StateChanged;
            }
            if (handlers is null) continue;
            foreach (EventHandler<PlaybackSnapshot> handler in handlers.GetInvocationList())
            {
                try { handler(this, next); }
                catch (Exception) { /* A subscriber must not interrupt playback or other subscribers. */ }
            }
        }
    }
}
