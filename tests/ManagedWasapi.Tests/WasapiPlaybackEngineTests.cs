using NUnit.Framework;

namespace ManagedWasapi.Tests;

[TestFixture]
internal sealed class WasapiPlaybackEngineTests
{
    private static readonly TimeSpan Limit = ScriptedStream.Limit;
    private const uint Rate = 8000;

    [Test]
    public async Task EngineDrainsAndPublishesEofAfterFinalPcm()
    {
        var source = new TestPcmSource(32);
        ScriptedStream stream = null!;
        TaskCompletionSource<float[]> pcm = new(TaskCreationOptions.RunContinuationsAsynchronously);
        using var engine = new WasapiPlaybackEngine(Rate, render => new WasapiOutput(render, Rate, (_, ready) =>
        {
            stream = new ScriptedStream(ready);
            stream.Released = (samples, _) =>
            {
                if (samples[0] == 0 || pcm.Task.IsCompleted) return;

                stream.Queued = 64;
                pcm.TrySetResult(samples);
            };
            return stream;
        }, Limit));
        var done = WatchTerminal(engine);
        await engine.LoadAsync(new PlaybackTrack((rate, _) =>
        {
            Assert.That(rate, Is.EqualTo(Rate));
            return ValueTask.FromResult<IPcmSource>(source);
        }));
        await engine.PlayAsync();
        stream.Signal();
        float[] firstPacket = await pcm.Task.WaitAsync(Limit);
        Assert.That(firstPacket.Take(64), Is.All.EqualTo(.2f));
        Assert.That(firstPacket.Skip(64), Is.All.Zero);
        stream.Queued = 0;
        PlaybackSnapshot final = await done.WaitAsync(Limit);
        await source.Disposed.Task.WaitAsync(Limit);
        Assert.Multiple(() =>
        {
            Assert.That(final.Status, Is.EqualTo(PlaybackStatus.Ended), final.ErrorDetails);
            Assert.That(final.Position, Is.EqualTo(TimeSpan.FromSeconds(32d / Rate)));
            Assert.That(source.DisposeCount, Is.EqualTo(1));
            Assert.That(stream.Stops, Is.EqualTo(1));
        });
    }

    [Test]
    public async Task PauseKeepsNativeQueueAndSeekFlushesWhilePaused()
    {
        var source = new TestPcmSource(Rate * 2);
        ScriptedStream stream = null!;
        using var engine = CreateEngine(value => stream = value);
        await engine.LoadAsync(new PlaybackTrack((_, _) => ValueTask.FromResult<IPcmSource>(source)));
        await engine.PlayAsync();
        int resets = stream.Resets;
        await engine.PauseAsync();
        Assert.That(stream.Resets, Is.EqualTo(resets));
        Assert.That(engine.Snapshot.Status, Is.EqualTo(PlaybackStatus.Paused));
        await engine.SeekAsync(TimeSpan.FromSeconds(.5));
        Assert.That(await source.Sought.Task.WaitAsync(Limit), Is.EqualTo(4000));
        Assert.That(stream.Resets, Is.GreaterThan(resets));
        await engine.PlayAsync();
        Assert.That(stream.Starts, Is.EqualTo(2));
        await engine.SetRateAsync(1.5);
        Assert.That(engine.Rate, Is.EqualTo(1.5));
        Assert.That(stream.Starts, Is.EqualTo(3));
        await engine.StopAsync();
        await source.Disposed.Task.WaitAsync(Limit);
        Assert.That(engine.Snapshot.Position, Is.EqualTo(TimeSpan.Zero));
    }

    [Test]
    public async Task StopCancelsOpeningAndDisposesLateFactoryResult()
    {
        var source = new TestPcmSource(32);
        var factory = new TaskCompletionSource<IPcmSource>(TaskCreationOptions.RunContinuationsAsynchronously);
        var entered = new TaskCompletionSource<CancellationToken>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var engine = CreateEngine(_ => Assert.Fail("Superseded factory must not open an output."));
        await engine.LoadAsync(new PlaybackTrack((_, token) =>
        {
            entered.TrySetResult(token);
            return new ValueTask<IPcmSource>(factory.Task);
        }));
        Task playing = engine.PlayAsync();
        CancellationToken sourceToken = await entered.Task.WaitAsync(Limit);
        await engine.StopAsync();
        await playing.WaitAsync(Limit);
        factory.SetResult(source);
        await source.Disposed.Task.WaitAsync(Limit);
        Assert.Multiple(() =>
        {
            Assert.That(sourceToken.IsCancellationRequested, Is.True);
            Assert.That(source.DisposeCount, Is.EqualTo(1));
            Assert.That(engine.Snapshot.Status, Is.EqualTo(PlaybackStatus.Stopped));
        });
    }

    [Test]
    public async Task ReplacementSupersedesBlockedBufferingAndCancelsProducer()
    {
        var blocked = new BlockingSource();
        ScriptedStream stream = null!;
        using var engine = CreateEngine(value => stream = value);
        await engine.LoadAsync(new PlaybackTrack((_, _) => ValueTask.FromResult<IPcmSource>(blocked)));
        Task playing = engine.PlayAsync();
        await blocked.Entered.Task.WaitAsync(Limit);
        var replacement = new TestPcmSource(16);
        var track = new PlaybackTrack((_, _) => ValueTask.FromResult<IPcmSource>(replacement));
        await engine.LoadAsync(track);
        await playing.WaitAsync(Limit);
        await blocked.Disposed.Task.WaitAsync(Limit);
        var done = WatchTerminal(engine);
        await engine.PlayAsync();
        stream.Signal();
        Assert.That((await done.WaitAsync(Limit)).Track, Is.SameAs(track));
    }

    [Test]
    public async Task CallerCancellationStopsBufferingWithoutFaultingTrack()
    {
        var blocked = new BlockingSource();
        using var cancellation = new CancellationTokenSource();
        using var engine = CreateEngine(_ => Assert.Fail("Canceled buffering must not open an output."));
        await engine.LoadAsync(new PlaybackTrack((_, _) => ValueTask.FromResult<IPcmSource>(blocked)));
        Task playing = engine.PlayAsync(cancellation.Token);
        await blocked.Entered.Task.WaitAsync(Limit);
        await cancellation.CancelAsync();
        Assert.That(async () => await playing.WaitAsync(Limit), Throws.InstanceOf<OperationCanceledException>());
        await blocked.Disposed.Task.WaitAsync(Limit);
        Assert.That(engine.Snapshot.Status, Is.EqualTo(PlaybackStatus.Stopped));
    }

    [Test]
    public async Task SnapshotSubscriberCanStopAndBrokenSubscriberDoesNotInterruptIt()
    {
        using var engine = CreateEngine(_ => { });
        var stopped = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        engine.StateChanged += (_, _) => throw new InvalidOperationException("test subscriber");
        engine.StateChanged += (_, state) =>
        {
            if (state.Status != PlaybackStatus.Playing) return;
            engine.StopAsync().GetAwaiter().GetResult();
            stopped.TrySetResult();
        };
        await engine.LoadAsync(new PlaybackTrack((_, _) => ValueTask.FromResult<IPcmSource>(new TestPcmSource(Rate))));
        await engine.PlayAsync();
        await stopped.Task.WaitAsync(Limit);
        Assert.That(engine.Snapshot.Status, Is.EqualTo(PlaybackStatus.Stopped));
    }

    [Test]
    public async Task GainMuteAndBalanceAffectRenderedPcm()
    {
        ScriptedStream stream = null!;
        using var engine = CreateEngine(value => stream = value);
        await engine.SetBalanceAsync(1);
        await engine.SetVolumeAsync(2);
        await engine.SetRateAsync(2);
        await engine.SetEqualizerAsync(EqualizerSettings.Flat);
        engine.SetSpectrumEnabled(true);
        await engine.LoadAsync(new PlaybackTrack((_, _) => ValueTask.FromResult<IPcmSource>(new TestPcmSource(Rate))));
        await engine.PlayAsync();
        float[] packet = await PullAsync(stream);
        Assert.Multiple(() =>
        {
            Assert.That(engine.Snapshot.Volume, Is.EqualTo(1));
            Assert.That(engine.Rate, Is.EqualTo(2));
            Assert.That(engine.Balance, Is.EqualTo(1));
            Assert.That(packet.Where((_, index) => index % 2 == 0), Is.All.Zero);
            Assert.That(packet[^1], Is.GreaterThan(0));
        });
        await engine.SetMutedAsync(true);
        Assert.That((await PullAsync(stream))[^1], Is.Zero);
        Assert.That(await PullAsync(stream), Is.All.Zero);
    }

    [Test]
    public async Task UnderrunRendersSilenceWithoutEndingTheTrack()
    {
        StallingSource source = new();
        ScriptedStream stream = null!;
        using var engine = new WasapiPlaybackEngine(Rate, render => new WasapiOutput(render, Rate,
            (_, ready) => stream = new ScriptedStream(ready, 4096), Limit));
        var done = WatchTerminal(engine);
        await engine.LoadAsync(new PlaybackTrack((_, _) => ValueTask.FromResult<IPcmSource>(source)));
        await engine.PlayAsync();
        await source.Waiting.Task.WaitAsync(Limit);

        Assert.That(await PullAsync(stream), Is.All.EqualTo(.2f));
        Assert.That(await PullAsync(stream), Is.All.Zero);
        Assert.That(engine.Snapshot.Status, Is.EqualTo(PlaybackStatus.Playing));
        source.Resume.TrySetResult();
        await source.ReturningEof.Task.WaitAsync(Limit);
        stream.Signal();
        Assert.That((await done.WaitAsync(Limit)).Status, Is.EqualTo(PlaybackStatus.Ended));
    }

    [Test]
    public async Task StopSupersedesAStartBlockedInTheDevice()
    {
        using ManualResetEventSlim release = new(false);
        TaskCompletionSource nativeStart = new(TaskCreationOptions.RunContinuationsAsynchronously);
        var source = new TestPcmSource(Rate);
        ScriptedStream stream = null!;
        using var engine = CreateEngine(value =>
        {
            stream = value;
            value.Starting = () =>
            {
                nativeStart.TrySetResult();
                release.Wait(TimeSpan.FromSeconds(20));
            };
        });
        await engine.LoadAsync(new PlaybackTrack((_, _) => ValueTask.FromResult<IPcmSource>(source)));
        Task play = engine.PlayAsync();
        try
        {
            await nativeStart.Task.WaitAsync(Limit);
            await engine.StopAsync();
            await play.WaitAsync(Limit);
            await source.Disposed.Task.WaitAsync(Limit);
            Assert.That(engine.Snapshot.Status, Is.EqualTo(PlaybackStatus.Stopped));
            Assert.That(stream.Closed.Task.IsCompleted, Is.False);
        }
        finally { release.Set(); }
        await stream.Closed.Task.WaitAsync(Limit);
    }

    [Test]
    public async Task DisposeCancelsAnInProgressSeekAndWaitsForSourceCleanup()
    {
        var source = new BlockingSeekSource();
        using var engine = CreateEngine(_ => { });
        await engine.LoadAsync(new PlaybackTrack((_, _) => ValueTask.FromResult<IPcmSource>(source)));
        await engine.PlayAsync();
        await engine.SeekAsync(TimeSpan.FromSeconds(1));
        await source.Seeking.Task.WaitAsync(Limit);

        engine.Dispose();

        Assert.That(source.Disposed.Task.IsCompleted, Is.True);
    }

    [Test]
    public async Task NativeFailureReachesTheSnapshotAndDisposesTheSource()
    {
        ScriptedStream stream = null!;
        var source = new TestPcmSource(Rate * 2);
        using var engine = CreateEngine(value => stream = value);
        Task<PlaybackSnapshot> done = WatchTerminal(engine);
        await engine.LoadAsync(new PlaybackTrack((_, _) => ValueTask.FromResult<IPcmSource>(source)));
        await engine.PlayAsync();

        stream.Queued = stream.Capacity + 1;
        stream.Signal();
        PlaybackSnapshot failed = await done.WaitAsync(Limit);
        await source.Disposed.Task.WaitAsync(Limit);

        Assert.Multiple(() =>
        {
            Assert.That(failed.Status, Is.EqualTo(PlaybackStatus.Faulted));
            Assert.That(failed.ErrorDetails, Does.Contain("padding exceeds buffer capacity"));
            Assert.That(source.DisposeCount, Is.EqualTo(1));
        });
    }

    [Test]
    public async Task RefusedSeekFaultsInsteadOfCorruptingTheSourcePosition()
    {
        var source = new TestPcmSource(Rate * 2, canSeek: false);
        using var engine = CreateEngine(_ => { });
        Task<PlaybackSnapshot> done = WatchTerminal(engine);
        await engine.LoadAsync(new PlaybackTrack((_, _) => ValueTask.FromResult<IPcmSource>(source)));
        await engine.PlayAsync();
        await engine.SeekAsync(TimeSpan.FromSeconds(.5));

        PlaybackSnapshot failed = await done.WaitAsync(Limit);
        await source.Disposed.Task.WaitAsync(Limit);

        Assert.Multiple(() =>
        {
            Assert.That(failed.Status, Is.EqualTo(PlaybackStatus.Faulted));
            Assert.That(failed.ErrorDetails, Does.Contain("refused the requested seek"));
            Assert.That(source.DisposeCount, Is.EqualTo(1));
        });
    }

    private static async Task<float[]> PullAsync(ScriptedStream stream)
    {
        var pulled = new TaskCompletionSource<float[]>(TaskCreationOptions.RunContinuationsAsynchronously);
        stream.Released = (samples, _) => pulled.TrySetResult(samples);
        stream.Signal();
        return await pulled.Task.WaitAsync(Limit);
    }

    private sealed class StallingSource : IPcmSource
    {
        private int calls;
        internal readonly TaskCompletionSource Waiting = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly TaskCompletionSource Resume = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly TaskCompletionSource ReturningEof = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public int Read(Span<float> destination, int frames) => throw new NotSupportedException();

        public int Read(Span<float> destination, int frames, CancellationToken cancellationToken)
        {
            if (++calls == 1)
            {
                destination.Fill(.25f);
                return frames;
            }
            Waiting.TrySetResult();
            Resume.Task.WaitAsync(Limit, cancellationToken).GetAwaiter().GetResult();
            ReturningEof.TrySetResult();
            return 0;
        }

        public bool Seek(long frame) => false;
        public void Dispose() => Resume.TrySetResult();
    }

    private sealed class BlockingSeekSource : IPcmSource
    {
        internal readonly TaskCompletionSource Seeking = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly TaskCompletionSource Disposed = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public int Read(Span<float> destination, int frames)
        {
            destination.Clear();
            return frames;
        }

        public bool Seek(long frame) => throw new NotSupportedException();

        public bool Seek(long frame, CancellationToken cancellationToken)
        {
            Seeking.TrySetResult();
            if (!cancellationToken.WaitHandle.WaitOne(Limit)) throw new TimeoutException();
            cancellationToken.ThrowIfCancellationRequested();
            return false;
        }

        public void Dispose() => Disposed.TrySetResult();
    }

    private static WasapiPlaybackEngine CreateEngine(Action<ScriptedStream> created) =>
        new(Rate, render => new WasapiOutput(render, Rate, (_, ready) =>
        {
            var stream = new ScriptedStream(ready);
            created(stream);
            return stream;
        }, Limit));

    private static Task<PlaybackSnapshot> WatchTerminal(WasapiPlaybackEngine engine)
    {
        TaskCompletionSource<PlaybackSnapshot> done = new(TaskCreationOptions.RunContinuationsAsynchronously);
        engine.StateChanged += (_, state) =>
        {
            if (state.Status is PlaybackStatus.Ended or PlaybackStatus.Faulted) done.TrySetResult(state);
        };
        return done.Task;
    }

    private sealed class BlockingSource : IPcmSource
    {
        internal TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource Disposed { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public int Read(Span<float> destination, int frames) => throw new NotSupportedException();

        public int Read(Span<float> destination, int frames, CancellationToken cancellationToken)
        {
            Entered.TrySetResult();
            if (!cancellationToken.WaitHandle.WaitOne(Limit)) throw new TimeoutException();
            cancellationToken.ThrowIfCancellationRequested();
            return 0;
        }

        public bool Seek(long frame) => false;
        public void Dispose() => Disposed.TrySetResult();
    }
}
