using NUnit.Framework;

namespace ManagedWasapi.Tests;

[TestFixture]
internal sealed class WasapiActivationTests
{
    [TestCase("com", "")]
    [TestCase("enumerator", "com")]
    [TestCase("device", "1,com")]
    [TestCase("client", "2,1,com")]
    [TestCase("initialize", "2,1,3,com")]
    [TestCase("capacity", "2,1,3,com")]
    [TestCase("event", "2,1,3,com")]
    [TestCase("renderer", "2,1,3,com")]
    public void FailedStageReleasesOnlyAcquiredResources(string stage, string expected)
    {
        using AutoResetEvent ready = new(false);
        var native = new Activation(stage);
        Assert.That(() => NativeWasapiStream.Open(48000, ready, native), Throws.TypeOf<WasapiException>());
        Assert.That(string.Join(",", native.Released), Is.EqualTo(expected));
    }

    [TestCase(false)]
    [TestCase(true)]
    public void SuccessfulActivationUsesSharedEventModeAndBalancesCom(bool schedulerUnavailable)
    {
        using AutoResetEvent ready = new(false);
        var native = new Activation(null, schedulerUnavailable);
        var stream = NativeWasapiStream.Open(44100, ready, native);
        Assert.That(stream.Capacity, Is.EqualTo(256));
        stream.Dispose();
        stream.Dispose();
        Assert.Multiple(() =>
        {
            Assert.That(native.Mode, Is.Zero);
            Assert.That(native.Flags, Is.EqualTo(0x88040000u));
            Assert.That(native.Duration, Is.Zero);
            Assert.That(native.Period, Is.Zero);
            Assert.That(native.SampleRate, Is.EqualTo(44100));
            Assert.That(native.EventHandle, Is.EqualTo(ready.SafeWaitHandle.DangerousGetHandle()));
            Assert.That(string.Join(",", native.Released), Is.EqualTo(schedulerUnavailable ? "2,1,4,3,com" : "2,1,4,3,5,com"));
        });
    }

    private sealed class Activation(string? failure, bool schedulerUnavailable = false) : IWasapiActivation
    {
        internal readonly List<string> Released = [];
        internal int Mode;
        internal uint Flags;
        internal long Duration;
        internal long Period;
        internal uint SampleRate;
        internal nint EventHandle;

        public int InitializeCom() => failure == "com" ? unchecked((int)0x80010106) : 1; // S_FALSE
        public void UninitializeCom() => Released.Add("com");
        public int CreateEnumerator(out nint enumerator) => Acquire("enumerator", 1, out enumerator);
        public int GetDefaultEndpoint(nint enumerator, out nint device) => Acquire("device", 2, out device);
        public int ActivateClient(nint device, out nint client) => Acquire("client", 3, out client);

        public int InitializeStream(nint client, int mode, uint flags, long duration, long period, NativeWasapiStream.WaveFormat format)
        {
            (Mode, Flags, Duration, Period, SampleRate) = (mode, flags, duration, period, format.SampleRate);
            return Result("initialize");
        }

        public int GetBufferSize(nint client, out uint frames)
        {
            frames = 256;
            return Result("capacity");
        }

        public int SetEvent(nint client, nint handle)
        {
            EventHandle = handle;
            return Result("event");
        }

        public int GetRenderer(nint client, out nint renderer) => Acquire("renderer", 4, out renderer);
        public nint RegisterScheduler() => schedulerUnavailable ? throw new EntryPointNotFoundException() : 5;
        public void RevertScheduler(nint handle) => Released.Add(handle.ToString());
        public void ReleaseInterface(nint instance) => Released.Add(instance.ToString());

        private int Result(string stage) => failure == stage ? unchecked((int)0x80004005) : 0;

        private int Acquire(string stage, nint handle, out nint result)
        {
            int hr = Result(stage);
            result = hr < 0 ? 0 : handle;
            return hr;
        }
    }
}
