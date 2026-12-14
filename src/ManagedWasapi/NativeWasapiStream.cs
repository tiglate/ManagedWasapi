using System.Runtime.InteropServices;

namespace ManagedWasapi;

// Every interface, the COM apartment, and the MMCSS registration belong to the render thread.
internal sealed unsafe partial class NativeWasapiStream : IWasapiStream
{
    private const uint InProcessServer = 1;
    private const uint ActivationContext = 0x17;
    internal const uint StreamFlags = 0x00040000 | 0x08000000 | 0x80000000;
    private static readonly Guid EnumeratorClass = new("BCDE0395-E52F-467C-8E3D-C4579291692E");
    private static readonly Guid EnumeratorInterface = new("A95664D2-9614-4F35-A746-DE8DB63617E6");
    private static readonly Guid ClientInterface = new("1CB9AD4C-DBFA-4C32-B178-C2F568A703B2");
    private static readonly Guid RenderInterface = new("F294ACFC-3146-4483-A7BF-ADDCA7C260E2");

    private bool initialized;
    private bool running;
    private nint scheduler;
    private nint client;
    private nint renderer;

    private readonly IWasapiActivation activation;
    private NativeWasapiStream(IWasapiActivation activation) => this.activation = activation;

    [StructLayout(LayoutKind.Sequential, Pack = 1)]
    internal struct WaveFormat
    {
        internal ushort Tag;
        internal ushort Channels;
        internal uint SampleRate;
        internal uint BytesPerSecond;
        internal ushort BlockAlign;
        internal ushort BitsPerSample;
        internal ushort ExtraSize;
        internal ushort ValidBits;
        internal uint ChannelMask;
        internal Guid SubFormat;
    }

    internal static WaveFormat StereoFloat(uint rate) => new()
    {
        Tag = 0xFFFE,
        Channels = 2,
        SampleRate = rate,
        BytesPerSecond = checked(rate * 8),
        BlockAlign = 8,
        BitsPerSample = 32,
        ExtraSize = 22,
        ValidBits = 32,
        ChannelMask = 3,
        SubFormat = new("00000003-0000-0010-8000-00AA00389B71")
    };

    [LibraryImport("ole32.dll")] private static partial int CoInitializeEx(nint reserved, uint flags);
    [LibraryImport("ole32.dll")] private static partial void CoUninitialize();
    [LibraryImport("ole32.dll")] private static partial int CoCreateInstance(Guid* classId, nint outer, uint context, Guid* interfaceId, nint* instance);
    [LibraryImport("avrt.dll", StringMarshalling = StringMarshalling.Utf16)] private static partial nint AvSetMmThreadCharacteristicsW(string task, uint* index);
    [LibraryImport("avrt.dll")][return: MarshalAs(UnmanagedType.Bool)] private static partial bool AvRevertMmThreadCharacteristics(nint handle);

    internal static IWasapiStream Open(uint rate, WaitHandle ready) => Open(rate, ready, ComActivation.Instance);

    internal static IWasapiStream Open(uint rate, WaitHandle ready, IWasapiActivation activation)
    {
        NativeWasapiStream stream = new(activation);
        try
        {
            Check(activation.InitializeCom(), "initialize COM");
            stream.initialized = true; // S_FALSE also increments COM's per-thread initialization count.
            stream.OpenClient(rate, ready);
            try
            {
                stream.scheduler = activation.RegisterScheduler();
            }
            catch (Exception error) when (error is DllNotFoundException or EntryPointNotFoundException)
            {
                // MMCSS is optional.
            }
            return stream;
        }
        catch
        {
            stream.Dispose();
            throw;
        }
    }

    private void OpenClient(uint rate, WaitHandle ready)
    {
        Check(activation.CreateEnumerator(out nint enumerator), "create the endpoint enumerator");
        try
        {
            Check(activation.GetDefaultEndpoint(enumerator, out nint device), "find the default multimedia render endpoint");
            try
            {
                Check(activation.ActivateClient(device, out nint activated), "activate the WASAPI client");
                client = activated;
            }
            finally
            {
                activation.ReleaseInterface(device);
            }
        }
        finally
        {
            activation.ReleaseInterface(enumerator);
        }

        WaveFormat format = StereoFloat(rate);
        Check(activation.InitializeStream(client, 0, StreamFlags, 0, 0, format), "initialize the shared stereo render stream");
        Check(activation.GetBufferSize(client, out uint frames), "get the render buffer size");
        if (frames == 0 || frames > int.MaxValue / 8)
            throw new InvalidDataException("WASAPI returned an invalid buffer size.");
        Capacity = frames;
        Check(activation.SetEvent(client, ready.SafeWaitHandle.DangerousGetHandle()), "register the render event");
        Check(activation.GetRenderer(client, out nint service), "get the WASAPI render service");
        renderer = service;
    }
    public uint Capacity { get; private set; }

    public uint Padding
    {
        get
        {
            uint frames = 0;
            Check(((delegate* unmanaged[Stdcall]<nint, uint*, int>)Slot(client, 6))(client, &frames), "get render buffer padding");
            return frames;
        }
    }

    public nint Acquire(uint frames)
    {
        nint data = 0;
        Check(((delegate* unmanaged[Stdcall]<nint, uint, nint*, int>)Slot(renderer, 3))(renderer, frames, &data), "get a render packet");
        return data;
    }

    public void Release(uint frames, bool silent) =>
        Check(((delegate* unmanaged[Stdcall]<nint, uint, uint, int>)Slot(renderer, 4))(renderer, frames, silent ? 2u : 0u),
            "release the render packet");

    public void Start()
    {
        Check(Invoke(client, 10), "start rendering");
        running = true;
    }

    public void Stop()
    {
        Check(Invoke(client, 11), "stop rendering");
        running = false;
    }

    public void Reset() => Check(Invoke(client, 12), "reset the render buffer");

    public void Dispose()
    {
        if (running) _ = Invoke(client, 11);
        running = false;
        if (renderer != 0) activation.ReleaseInterface(renderer);
        renderer = 0;
        if (client != 0) activation.ReleaseInterface(client);
        client = 0;
        try
        {
            if (scheduler != 0) activation.RevertScheduler(scheduler);
        }
        catch (Exception error) when (error is DllNotFoundException or EntryPointNotFoundException)
        {
            // COM still needs to be uninitialized if the optional scheduler is unavailable.
        }
        finally
        {
            scheduler = 0;
            if (initialized) activation.UninitializeCom();
            initialized = false;
        }
    }

    private static nint Slot(nint instance, int index) => (*(nint**)instance)[index];
    private static int Invoke(nint instance, int slot) => ((delegate* unmanaged[Stdcall]<nint, int>)Slot(instance, slot))(instance);
    private sealed class ComActivation : IWasapiActivation
    {
        internal static readonly ComActivation Instance = new();
        public int InitializeCom() => CoInitializeEx(0, 0);
        public void UninitializeCom() => CoUninitialize();

        public int CreateEnumerator(out nint enumerator)
        {
            Guid clsid = EnumeratorClass, iid = EnumeratorInterface;
            nint result = 0;
            int hr = CoCreateInstance(&clsid, 0, InProcessServer, &iid, &result);
            enumerator = result;
            return hr;
        }

        public int GetDefaultEndpoint(nint enumerator, out nint device)
        {
            nint result = 0;
            // IMMDeviceEnumerator::GetDefaultAudioEndpoint(eRender, eMultimedia).
            int hr = ((delegate* unmanaged[Stdcall]<nint, int, int, nint*, int>)Slot(enumerator, 4))(enumerator, 0, 1, &result);
            device = result;
            return hr;
        }

        public int ActivateClient(nint device, out nint client)
        {
            Guid iid = ClientInterface;
            nint result = 0;
            int hr = ((delegate* unmanaged[Stdcall]<nint, Guid*, uint, nint, nint*, int>)Slot(device, 3))(
                device, &iid, ActivationContext, 0, &result);
            client = result;
            return hr;
        }

        public int InitializeStream(nint client, int mode, uint flags, long duration, long period, WaveFormat format) =>
            ((delegate* unmanaged[Stdcall]<nint, int, uint, long, long, WaveFormat*, Guid*, int>)Slot(client, 3))(
                client, mode, flags, duration, period, &format, null);

        public int GetBufferSize(nint client, out uint frames)
        {
            uint result = 0;
            int hr = ((delegate* unmanaged[Stdcall]<nint, uint*, int>)Slot(client, 4))(client, &result);
            frames = result;
            return hr;
        }

        public int SetEvent(nint client, nint handle) =>
            ((delegate* unmanaged[Stdcall]<nint, nint, int>)Slot(client, 13))(client, handle);

        public int GetRenderer(nint client, out nint renderer)
        {
            Guid iid = RenderInterface;
            nint result = 0;
            int hr = ((delegate* unmanaged[Stdcall]<nint, Guid*, nint*, int>)Slot(client, 14))(client, &iid, &result);
            renderer = result;
            return hr;
        }

        public nint RegisterScheduler()
        {
            uint index = 0;
            return AvSetMmThreadCharacteristicsW("Pro Audio", &index);
        }

        public void RevertScheduler(nint handle) => _ = AvRevertMmThreadCharacteristics(handle);

        public void ReleaseInterface(nint instance) =>
            _ = ((delegate* unmanaged[Stdcall]<nint, uint>)Slot(instance, 2))(instance);
    }
    private static void Check(int result, string operation)
    {
        if (result < 0) throw new WasapiException(operation, result);
    }
}

internal interface IWasapiActivation
{
    int InitializeCom();
    void UninitializeCom();
    int CreateEnumerator(out nint enumerator);
    int GetDefaultEndpoint(nint enumerator, out nint device);
    int ActivateClient(nint device, out nint client);
    int InitializeStream(nint client, int mode, uint flags, long duration, long period, NativeWasapiStream.WaveFormat format);
    int GetBufferSize(nint client, out uint frames);
    int SetEvent(nint client, nint handle);
    int GetRenderer(nint client, out nint renderer);
    nint RegisterScheduler();
    void RevertScheduler(nint handle);
    void ReleaseInterface(nint instance);
}
