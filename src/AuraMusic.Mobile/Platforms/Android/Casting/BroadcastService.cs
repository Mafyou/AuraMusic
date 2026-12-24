namespace AuraMusic.Mobile.Casting;

/// <summary>
/// Master side: captures what the phone plays (YouTube Music, Spotify…), encodes it to Opus
/// and pushes it to every listener, over Bluetooth Classic RFCOMM and, when on the same Wi-Fi, over TCP too:
/// listeners connected both ways keep the first copy of each numbered packet.
/// </summary>
[Service(Exported = false, ForegroundServiceType = ForegroundService.TypeMediaProjection)]
public sealed class BroadcastService : Service
{
    public const string ExtraResultCode = "resultCode";
    public const string ExtraResultData = "resultData";

    // Replaced as a whole under the lock, read without it: the capture and encode loops look at it 50 times a second
    // and must neither wait for a link being added nor copy the list each time.
    readonly Lock listenersLock = new();
    ImmutableArray<ListenerLink> listeners = [];
    CancellationTokenSource? cts;
    MediaProjection? projection;
    AudioRecord? recorder;
    Thread? captureThread;

    const int FrameLength = AuraProtocol.FrameSamples * AuraProtocol.Channels;
    const int FramesPerSecond = AuraProtocol.SampleRate / AuraProtocol.FrameSamples;
    volatile bool nativeEncoder;

    // Captured frames are rented, not allocated: 50 fresh arrays a second kept the GC busy, and on Android
    // every .NET collection also stops the Java side, audio threads included.
    static readonly ArrayPool<short> FramePool = ArrayPool<short>.Shared;

    // Up to 500 ms of captured audio waiting for the encoder; past that the oldest is dropped (and returned).
    readonly Channel<short[]> toEncode = Channel.CreateBounded<short[]>(
        new BoundedChannelOptions(25) { FullMode = BoundedChannelFullMode.DropOldest, SingleReader = true, SingleWriter = true },
        dropped => FramePool.Return(dropped));
    BluetoothServerSocket? server;
    LanServer? lan;

    // Phones that already connected over Bluetooth (so, paired): the only ones accepted over Wi-Fi, where
    // anybody on the network could otherwise reach the port.
    const string TrustedKey = "trustedListeners";
    readonly Lock trustLock = new();
    TrustedDevices trusted = TrustedDevices.Parse(Preferences.Get(TrustedKey, null));

    // Identifies this broadcast: a listener following it over two links only merges packets of the same session.
    readonly uint session = (uint)Random.Shared.NextInt64(uint.MaxValue + 1L);

    public override IBinder? OnBind(Intent? intent) => null;

    public override StartCommandResult OnStartCommand(Intent? intent, StartCommandFlags flags, int startId)
    {
        if (intent is null || intent.Action == AuraNotifications.ActionStop || cts is not null)
        {
            if (intent?.Action == AuraNotifications.ActionStop)
                StopSelf();
            return StartCommandResult.NotSticky;
        }

        // Android 14+: the foreground service must be running before the projection is created.
        AuraNotifications.StartForeground(this, AppStrings.NotificationBroadcasting, ForegroundService.TypeMediaProjection);
        try
        {
            Start(intent);
        }
        catch (Exception ex)
        {
            Log.Error(AuraLog.Tag, $"Broadcast did not start: {ex}");
            AuraHub.Publish(new Failed(AuraProblem.ReasonOf(ex, AppStrings.ErrorUnexpected)));
            StopSelf();
        }
        return StartCommandResult.NotSticky;
    }

    void Start(Intent intent)
    {
        var adapter = ((BluetoothManager)GetSystemService(BluetoothService)!).Adapter;
        if (adapter is not { IsEnabled: true })
            throw new AuraProblem(AppStrings.ErrorBluetoothOffBroadcast);

        var resultCode = intent.GetIntExtra(ExtraResultCode, 0);
#pragma warning disable CA1422 // the typed overload only exists on API 33+
        var resultData = (Intent)intent.GetParcelableExtra(ExtraResultData)!;
#pragma warning restore CA1422
        var projectionManager = (MediaProjectionManager)GetSystemService(MediaProjectionService)!;
        projection = projectionManager.GetMediaProjection(resultCode, resultData)
            ?? throw new AuraProblem(AppStrings.ErrorCaptureDenied);
        projection.RegisterCallback(new ProjectionStoppedCallback(this), null);

        recorder = CreateRecorder(projection);
        // BLE L2CAP topped out at ~14 kbps on our phones; RFCOMM over BR/EDR easily carries the stream.
        // Listeners find us among their paired devices through this SDP record.
        server = adapter.ListenUsingInsecureRfcommWithServiceRecord("AuraMusic", Java.Util.UUID.FromString(AuraProtocol.ServiceUuid.ToString()))!;

        cts = new CancellationTokenSource();
        var stoppingToken = cts.Token;
        new Thread(() => AcceptLoop(stoppingToken)) { IsBackground = true, Name = "AuraMusic accept" }.Start();
        StartLan(stoppingToken);
        captureThread = new Thread(() => Guarded("capture", () => CaptureLoop(stoppingToken), stoppingToken)) { IsBackground = true, Name = "AuraMusic capture" };
        captureThread.Start();
        _ = Task.Run(() => GuardedAsync("encoder", () => EncodeLoop(stoppingToken), stoppingToken));

        AuraHub.Publish(new Advertising());
    }

    /// <summary>
    /// Runs a loop of the broadcast on its own thread. On such a thread an exception takes the whole app down, and the
    /// broadcast cannot go on without its capture anyway: said on screen, and the service stops.
    /// </summary>
    void Guarded(string loop, Action run, CancellationToken stoppingToken)
    {
        try
        {
            run();
        }
        catch (Exception ex)
        {
            Fail(loop, ex, stoppingToken);
        }
    }

    /// <summary>
    /// The same for the encoder, on the thread pool: left to itself it died silently, the phone capturing on while
    /// its listeners heard nothing.
    /// </summary>
    async Task GuardedAsync(string loop, Func<Task> run, CancellationToken stoppingToken)
    {
        try
        {
            await run();
        }
        catch (System.OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            // Stopping.
        }
        catch (Exception ex)
        {
            Fail(loop, ex, stoppingToken);
        }
    }

    void Fail(string loop, Exception ex, CancellationToken stoppingToken)
    {
        if (stoppingToken.IsCancellationRequested)
            return; // stopping released what the loop was using under it
        Log.Error(AuraLog.Tag, $"Broadcast {loop} failed: {ex}");
        AuraHub.Publish(new Failed(AuraProblem.ReasonOf(ex, AppStrings.ErrorUnexpected)));
        StopSelf();
    }

    static AudioRecord CreateRecorder(MediaProjection projection)
    {
        var config = new AudioPlaybackCaptureConfiguration.Builder(projection)
            .AddMatchingUsage(AudioUsageKind.Media)!
            .AddMatchingUsage(AudioUsageKind.Game)!
            .AddMatchingUsage(AudioUsageKind.Unknown)!
            .Build();

        var format = new AudioFormat.Builder()
            .SetEncoding(AudioEncoding.Pcm16bit)!
            .SetSampleRate(AuraProtocol.SampleRate)!
            .SetChannelMask((ChannelOut)ChannelIn.Stereo)! // the binding types the mask as ChannelOut
            .Build()!;

        int minBuffer = AudioRecord.GetMinBufferSize(AuraProtocol.SampleRate, ChannelIn.Stereo, AudioEncoding.Pcm16bit);

        return new AudioRecord.Builder()
            .SetAudioFormat(format)!
            .SetBufferSizeInBytes(Math.Max(minBuffer, AuraProtocol.FrameSamples * AuraProtocol.Channels * sizeof(short)) * 4)!
            .SetAudioPlaybackCaptureConfig(config)!
            .Build()!;
    }

    /// <summary>Wi-Fi is a bonus: if the server cannot start, Bluetooth alone carries the stream as before.</summary>
    void StartLan(CancellationToken stoppingToken)
    {
        try
        {
            lan = new LanServer(session, DeviceName.Of(this));
            lan.Start((stream, close) => AddListener(new ListenerLink(stream, stream, Links.Wifi, close), stoppingToken), stoppingToken);
        }
        catch (SocketException ex)
        {
            Log.Warn(AuraLog.Tag, $"Wi-Fi link unavailable: {ex.Message}");
        }
    }

    /// <summary>
    /// Each link gets a thread of its own: its handshake and its writes block for as long as the radio stalls,
    /// and on the shared thread pool a few stalled listeners could hold up the encoder, and so everybody else.
    /// </summary>
    void AddListener(ListenerLink link, CancellationToken stoppingToken) =>
        new Thread(() => Serve(link, stoppingToken)) { IsBackground = true, Name = $"AuraMusic to {link.Kind}" }.Start();

    void Serve(ListenerLink link, CancellationToken stoppingToken)
    {
        try
        {
            var hello = link.Handshake(session);
            if (!Admit(link.Kind, hello))
            {
                Log.Warn(AuraLog.Tag, $"Refused {hello.Name} over Wi-Fi: never seen over Bluetooth");
                return;
            }

            lock (listenersLock)
                listeners = listeners.Add(link);
            PublishListeners();
            link.Run(stoppingToken);
        }
        catch (Exception ex)
        {
            // The listener left or went out of range, or stopping closed the link under this thread.
            if (!stoppingToken.IsCancellationRequested)
                Log.Info(AuraLog.Tag, $"{link.Name} {link.Kind} gone: {ex.Message}");
        }
        finally
        {
            lock (listenersLock)
                listeners = listeners.Remove(link);
            link.Dispose();
            if (!stoppingToken.IsCancellationRequested)
                PublishListeners();
        }
    }

    /// <summary>A Bluetooth connection proves the phone is paired, and earns it Wi-Fi access from then on.</summary>
    bool Admit(Links kind, Hello hello)
    {
        lock (trustLock)
        {
            if (kind == Links.Wifi)
                return trusted.Contains(hello.Id);

            var updated = trusted.With(hello.Id);
            if (!ReferenceEquals(updated, trusted))
            {
                trusted = updated;
                Preferences.Set(TrustedKey, updated.Serialize());
            }
            return true;
        }
    }

    void AcceptLoop(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            BluetoothSocket socket;
            try
            {
                socket = server!.Accept()!;
            }
            catch (Java.IO.IOException) when (stoppingToken.IsCancellationRequested)
            {
                return;
            }
            catch (Java.IO.IOException ex)
            {
                // Usually Bluetooth being turned off. Without a server nobody can join any more: stop for real
                // instead of capturing and encoding in the background behind an "error" screen.
                var adapter = ((BluetoothManager)GetSystemService(BluetoothService)!).Adapter;
                Log.Error(AuraLog.Tag, $"Bluetooth server lost: {ex}");
                AuraHub.Publish(new Failed(adapter is { IsEnabled: true }
                    ? AppStrings.ErrorConnectionLost
                    : AppStrings.ErrorBluetoothOffBroadcast));
                StopSelf();
                return;
            }

            AddListener(new ListenerLink(socket.InputStream!, socket.OutputStream!, Links.Bluetooth, socket.Close), stoppingToken);
        }
    }

    void PublishListeners()
    {
        ImmutableArray<string> names = [.. listeners.GroupBy(link => link.Id).Select(phone => phone.First().Name)]; // a phone may be on both links
        AuraHub.Publish(names.IsEmpty ? new Advertising() : new Streaming(names));
    }

    void CaptureLoop(CancellationToken stoppingToken)
    {
        // Audio priority keeps the capture on time, but not urgent-audio: that one belongs to Android's own
        // mixer and to the music app, which must never be starved by us.
        global::Android.OS.Process.SetThreadPriority(global::Android.OS.ThreadPriority.Audio);

        var analyzer = new SpectrumAnalyzer(SpectrumHub.Bands, AuraProtocol.SampleRate, AuraProtocol.Channels);
        int captured = 0;

        recorder!.StartRecording();
        while (!stoppingToken.IsCancellationRequested)
        {
            var pcm = FramePool.Rent(FrameLength); // may be longer than a frame: only FrameLength is used
            for (int read = 0; read < FrameLength;)
            {
                int count = recorder.Read(pcm, read, FrameLength - read);
                if (count <= 0)
                {
                    FramePool.Return(pcm);
                    toEncode.Writer.TryComplete();
                    // Said, unless it is our own stop that ended the recorder: the screen went on saying it shares
                    // while the listeners heard nothing.
                    Fail("capture", new AuraProblem(AppStrings.ErrorCaptureCut), stoppingToken);
                    return;
                }
                read += count;
            }

            // The visualizer only needs 25 updates a second, and none while nothing shows it.
            if (++captured % 2 == 0 && SpectrumHub.IsObserved)
            {
                var levels = new float[SpectrumHub.Bands];
                analyzer.Analyze(pcm.AsSpan(0, FrameLength), levels);
                SpectrumHub.Publish(levels);
            }

            bool anyListener = !listeners.IsEmpty;
            if (!anyListener || !toEncode.Writer.TryWrite(pcm))
                FramePool.Return(pcm);
            // Nothing is encoded while nobody listens: once a second, clear the links the last report still shows.
            if (!anyListener && captured % FramesPerSecond == 0)
                DiagnosticsHub.Publish(new MasterReport(nativeEncoder, AuraProtocol.Bitrate / 1000, 0, 0, []));
        }
        toEncode.Writer.TryComplete();
    }

    /// <summary>
    /// Encoding is the heavy part: it runs at normal priority, so if the phone is busy only the listeners
    /// may hiccup, never the sound of the phone itself.
    /// </summary>
    async Task EncodeLoop(CancellationToken stoppingToken)
    {
        using var encoder = OpusCodec.CreateEncoder(AuraProtocol.SampleRate, AuraProtocol.Channels, AuraProtocol.Bitrate);
        nativeEncoder = encoder.IsNative;
        Log.Info(AuraLog.Tag, encoder.IsNative ? "encoder: libopus" : "encoder: managed fallback (libopus did not load)");

        var packet = new byte[AuraProtocol.MaxPacketSize];
        uint sequence = 0;
        int bitrate = AuraProtocol.Bitrate;
        var statuses = new LinkStatus[4];
        var carries = new bool[4];
        long windowStart = Environment.TickCount64, reportStart = windowStart;
        var encoding = TimeSpan.Zero;
        var lastEncode = TimeSpan.Zero;
        int frames = 0;
        await foreach (var pcm in toEncode.Reader.ReadAllAsync(stoppingToken))
        {
            var targets = listeners;
            if (statuses.Length < targets.Length)
                (statuses, carries) = (new LinkStatus[targets.Length], new bool[targets.Length]);
            for (int i = 0; i < targets.Length; i++)
                statuses[i] = new LinkStatus(targets[i].Id, targets[i].Kind, targets[i].IsHealthyWifi);
            var plan = LinkRouter.Plan(statuses.AsSpan(0, targets.Length), carries);

            // More quality when Wi-Fi carries everyone; back to the Bluetooth-safe bitrate otherwise, and lower
            // still when more than two listeners share the master's Bluetooth radio.
            int wanted = plan.Bitrate;
            if (wanted != bitrate)
                encoder.Bitrate = bitrate = wanted;

            long started = Stopwatch.GetTimestamp();
            int length = encoder.Encode(pcm.AsSpan(0, FrameLength), AuraProtocol.FrameSamples, packet);
            lastEncode = Stopwatch.GetElapsedTime(started);
            encoding += lastEncode;
            FramePool.Return(pcm);

            uint frameSequence = sequence++;
            for (int i = 0; i < targets.Length; i++)
                if (carries[i]) // a Bluetooth link idles behind its phone's healthy Wi-Fi link
                    targets[i].Enqueue(frameSequence, packet.AsSpan(0, length));

            // Once a second, for the diagnostics screen.
            long sinceReport = Environment.TickCount64 - reportStart;
            if (sinceReport >= 1_000)
            {
                var links = ImmutableArray.CreateBuilder<LinkReport>(targets.Length);
                for (int i = 0; i < targets.Length; i++)
                    links.Add(targets[i].Report(sinceReport / 1000.0, carries[i]));
                DiagnosticsHub.Publish(new MasterReport(encoder.IsNative, bitrate / 1000, lastEncode.TotalMilliseconds, toEncode.Reader.Count, links.MoveToImmutable()));
                reportStart = Environment.TickCount64;
            }

            if (++frames > 0 && Environment.TickCount64 - windowStart >= 5_000)
            {
                // Must stay well under 20 ms per frame, or the listeners fall behind.
                Log.Info(AuraLog.Tag, $"encode {encoding.TotalMilliseconds / frames:F1} ms/frame at {bitrate / 1000} kbps, backlog {toEncode.Reader.Count}");
                windowStart = Environment.TickCount64;
                encoding = TimeSpan.Zero;
                frames = 0;
            }
        }
    }

    public override void OnDestroy()
    {
        cts?.Cancel();

        server?.Close();
        lan?.Dispose();

        ImmutableArray<ListenerLink> links;
        lock (listenersLock)
            (links, listeners) = (listeners, []);
        foreach (var link in links)
            link.Dispose();

        try { recorder?.Stop(); } catch (Java.Lang.IllegalStateException) { }
        captureThread?.Join(TimeSpan.FromSeconds(1));
        recorder?.Release();
        projection?.Stop();

        if (AuraHub.Current is not Failed) // keep the error on screen
            AuraHub.Publish(new Idle());
        DiagnosticsHub.Publish(new NoReport());
        base.OnDestroy();
    }

    sealed class ProjectionStoppedCallback(Service service) : MediaProjection.Callback
    {
        public override void OnStop() => service.StopSelf();
    }
}
