namespace ManagedWasapi;

/// <summary>
/// Decodes on its own thread into a ring buffer so that blocking work (files, the network, a slow codec) never runs on the audio
/// writer thread. The audio thread only copies frames out of the ring, and it does so without taking a lock.
/// </summary>
internal sealed class DecodePipeline : IDisposable
{
    private const int ChunkFrames = 4096;
    private readonly IPcmSource source;
    private readonly uint sampleRate;
    private readonly AudioRingBuffer ring;
    private readonly object gate = new();
    private readonly TaskCompletionSource ready = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource exited = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly CancellationTokenSource shutdown = new();
    private readonly Thread producer;
    private readonly TimeStretcher stretcher = new();
    private readonly float[] stretched = new float[ChunkFrames * 8 * AudioChannels.Channels];
    private long baseFrame;
    private double sourcePosition;
    private long inputFrames;
    private volatile float rate = 1f;
    private bool stretching;
    private long pendingSeek = -1;
    private volatile object epoch = new();
    private volatile object? endOfSource;
    private bool disposed;
    private Exception? failure;

    public DecodePipeline(IPcmSource source, uint sampleRate, long startFrame, double rate = 1.0)
    {
        ArgumentNullException.ThrowIfNull(source);
        this.rate = (float)rate;
        this.source = source;
        this.sampleRate = sampleRate;
        ring = new AudioRingBuffer((int)(sampleRate * 2), AudioChannels.Channels);
        baseFrame = startFrame;
        pendingSeek = startFrame > 0 ? startFrame : -1;
        producer = new Thread(Produce) { IsBackground = true, Name = "ManagedWasapi PCM producer" };
        producer.Start();
    }

    public TimeSpan Position
    {
        get
        {
            lock (gate) return TimeSpan.FromSeconds(SourceFrame() / sampleRate);
        }
    }

    /// <summary>Checks that the end belongs to the current decode position and the ring is empty.</summary>
    public bool IsFinished(object? observed) =>
        observed is not null && ReferenceEquals(observed, endOfSource) && ReferenceEquals(observed, epoch) && ring.Available == 0;

    /// <summary>Waits for initial buffering, EOF, or a decode failure.</summary>
    public async Task WaitUntilReadyAsync(TimeSpan timeout, CancellationToken cancellationToken)
    {
        await ready.Task.WaitAsync(timeout, cancellationToken).ConfigureAwait(false);
        if (Failure is { } error) throw new InvalidDataException(error.Message, error);
    }

    internal void WaitUntilReady(TimeSpan timeout, CancellationToken cancellationToken) =>
        WaitUntilReadyAsync(timeout, cancellationToken).GetAwaiter().GetResult();
    /// <summary>The decoder's failure, if decoding stopped because of one.</summary>
    public Exception? Failure
    {
        get
        {
            lock (gate) return failure;
        }
    }

    // The source frame being heard: where decoding has got to, minus what is still waiting in the ring (in source frames).
    private double SourceFrame()
    {
        int queued = ring.Available;
        if (queued == 0 && ReferenceEquals(endOfSource, epoch)) return baseFrame + inputFrames;
        return baseFrame + Math.Clamp(sourcePosition - queued * (double)rate, 0, inputFrames);
    }

    public void Seek(TimeSpan position) => SeekFrame(FrameAt(position, sampleRate));

    /// <summary>
    /// The frame at a time, counted exactly in ticks: through a double, 5.39 s at 48 kHz comes to 258719.99… and would start one frame
    /// early.
    /// </summary>
    public static long FrameAt(TimeSpan position, uint sampleRate) =>
        (long)((Int128)Math.Max(0, position.Ticks) * sampleRate / TimeSpan.TicksPerSecond);

    /// <summary>Changes the speed from the current position on; the frames already decoded at the old speed are dropped.</summary>
    public void SetRate(double newRate)
    {
        lock (gate)
        {
            long here = (long)SourceFrame();
            rate = (float)newRate;
            SeekFrameLocked(here);
        }
    }

    public void SetStart(TimeSpan position, double newRate)
    {
        lock (gate)
        {
            rate = (float)newRate;
            SeekFrameLocked(FrameAt(position, sampleRate));
        }
    }

    private void SeekFrame(long frame)
    {
        lock (gate) SeekFrameLocked(frame);
    }

    private void SeekFrameLocked(long frame)
    {
        epoch = new object();
        pendingSeek = frame;
        // The frames of the old position are dropped rather than played.
        ring.DiscardAll();
        baseFrame = frame;
        sourcePosition = 0;
        inputFrames = 0;
        // A failed producer has already exited. Publish its end for the new position
        // so the remaining native audio can drain and the engine can report the error.
        endOfSource = failure is null ? null : epoch;
        Monitor.PulseAll(gate);
    }

    /// <summary>
    /// Copies decoded frames into <paramref name="output"/> (called from the audio thread); the rest is filled with silence. This takes
    /// no lock and allocates nothing.
    /// </summary>
    /// <returns>The decode epoch that ended in this render, or <see langword="null"/> while decoding continues.</returns>
    public object? Render(Span<float> output)
    {
        object observed = epoch;
        int copied = ring.Read(output);
        output[(copied * AudioChannels.Channels)..].Clear();
        return IsFinished(observed) ? observed : null;
    }

    private void Produce()
    {
        float[] scratch = new float[ChunkFrames * AudioChannels.Channels];
        try
        {
            while (true)
            {
                long seekTo;
                object observed;
                lock (gate)
                {
                    while (!disposed && pendingSeek < 0 && endOfSource is not null) Monitor.Wait(gate);
                    if (disposed) return;
                    seekTo = pendingSeek;
                    pendingSeek = -1;
                    observed = epoch;
                }
                if (seekTo >= 0)
                {
                    // Reset the stretch state before publishing any samples from the new position.
                    if (!source.Seek(seekTo, shutdown.Token))
                        throw new NotSupportedException("The PCM source refused the requested seek.");
                    stretcher.Reset();
                    stretching = false;
                    continue;
                }

                // Wait for room in the ring without holding the lock: the audio thread must never wait for this thread.
                bool obsolete = false;
                while (ring.Free < ChunkFrames)
                {
                    lock (gate)
                    {
                        if (disposed) return;
                        if (pendingSeek >= 0 || observed != epoch)
                        {
                            obsolete = true;
                            break;
                        }
                    }
                    Thread.Sleep(1);
                }
                if (obsolete) continue;

                int frames = source.Read(scratch, ChunkFrames, shutdown.Token);
                if ((uint)frames > ChunkFrames)
                    throw new InvalidDataException("The PCM source returned an invalid frame count.");
                lock (gate)
                {
                    if (disposed) return;
                    if (observed != epoch) continue;
                    inputFrames += frames;
                }
                if (frames > 0 && !stretching && rate == 1f)
                {
                    Write(scratch, frames, observed, 1.0);
                    continue;
                }
                stretching = true;
                stretcher.Rate = rate;
                if (frames > 0) stretcher.Push(scratch, frames);
                else stretcher.Flush();
                bool current = true;
                while (current)
                {
                    int produced = stretcher.Pull(stretched);
                    if (produced == 0) break;
                    current = Write(stretched, produced, observed, rate);
                }
                if (!current) continue;
                if (frames == 0)
                {
                    lock (gate)
                    {
                        if (observed != epoch) continue;
                        endOfSource = observed;
                    }
                    ready.TrySetResult();
                }
            }
        }
        catch (Exception exception)
        {
            lock (gate)
            {
                failure = exception;
                endOfSource = epoch;
            }
            ready.TrySetResult();
        }
        finally
        {
            try { source.Dispose(); }
            catch (Exception) { /* Source cleanup must not fault an exiting worker. */ }
            finally { exited.TrySetResult(); }
        }
    }

    // Copies decoded frames into the ring; false when a seek or rate change made them obsolete.
    private bool Write(float[] data, int frames, object observed, double frameRate)
    {
        int done = 0;
        while (done < frames)
        {
            int written;
            lock (gate)
            {
                if (disposed || observed != epoch) return false;
                written = ring.Write(data.AsSpan(done * AudioChannels.Channels, (frames - done) * AudioChannels.Channels));
                if (written > 0)
                {
                    done += written;
                    sourcePosition += written * frameRate;
                    if (ring.Available >= sampleRate / 4) ready.TrySetResult();
                    continue;
                }
            }
            // The ring is full; wait for the audio thread to take some out.
            Thread.Sleep(1);
        }
        return true;
    }

    public void Dispose()
    {
        lock (gate)
        {
            if (disposed) return;
            disposed = true;
            Monitor.PulseAll(gate);
        }
        // Cancellation-aware sources can interrupt a pending read or seek. Legacy implementations
        // retain ownership on the producer until their blocking operation returns.
        _ = FinishDisposalAsync(shutdown.CancelAsync());
    }

    private async Task FinishDisposalAsync(Task cancel)
    {
        try { await cancel.ConfigureAwait(false); }
        catch (Exception) { /* Consumer cancellation registrations must not interrupt shutdown. */ }
        await exited.Task.ConfigureAwait(false);
        shutdown.Dispose();
    }

    internal void WaitForExit(TimeSpan timeout)
    {
        if (Thread.CurrentThread != producer) exited.Task.Wait(timeout);
    }
}
