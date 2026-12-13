using TrackTap.Core;
using TrackTap.Core.Capture;
using TrackTap.Core.Locator;
using TrackTap.Core.Recording;
using TrackTap.Core.Storage;

namespace TrackTap.Tests;

/// <summary>The controller's state machine, with a scripted locator and fake capture streams.</summary>
public class RecordingSessionTests
{
    private static readonly DateTime T0 = new(2026, 12, 12, 12, 0, 0, DateTimeKind.Utc);

    private sealed class FakeScanner : ITargetScanner
    {
        public TargetScan Next { get; set; } = TargetScan.Empty;

        public Exception? Throw { get; set; }

        public TargetScan Scan() => Throw is { } ex ? throw ex : Next;
    }

    private sealed class FakeStream(int pid, string name, int stream, IPacketSink sink, bool failStart) : ICaptureStream
    {
        private readonly long _startHns = QpcClock.NowHns();
        private long _packets;

        public int Stream => stream;

        public int ProcessId => pid;

        public bool IsRunning { get; private set; }

        public string? Failure { get; private set; }

        public string? StopReason { get; private set; }

        public bool Disposed { get; private set; }

        public void Start()
        {
            if (failStart) throw new CaptureStartException("activation failed");
            IsRunning = true;
            sink.OnStreamStarted(new StreamStartInfo(stream, pid, name, QpcClock.NowHns(), 441, "fake"));
        }

        public void Emit(int count, short value)
        {
            for (int i = 0; i < count; i++)
            {
                sink.OnPacket(Packets.Make(stream, _packets, _startHns), Pcm.Constant(441, value, value));
                _packets++;
            }
        }

        public void Fail(string error)
        {
            IsRunning = false;
            Failure = error;
            sink.OnStreamStopped(new StreamStopInfo(stream, StreamStopReason.Failed, error, QpcClock.NowHns(), _packets, _packets * 441, 0));
        }

        public void Stop(string? reason = null)
        {
            if (!IsRunning) return;
            IsRunning = false;
            StopReason = reason;
            sink.OnStreamStopped(new StreamStopInfo(stream, StreamStopReason.Requested, reason, QpcClock.NowHns(), _packets, _packets * 441, 0));
        }

        public void Dispose() => Disposed = true;
    }

    private sealed class FakeStreams : ICaptureStreamFactory
    {
        public List<FakeStream> Created { get; } = [];

        public int FailNextStarts { get; set; }

        public ICaptureStream Create(int processId, string processName, int stream, IPacketSink sink)
        {
            var created = new FakeStream(processId, processName, stream, sink, FailNextStarts-- > 0);
            Created.Add(created);
            return created;
        }
    }

    private sealed class Harness : IDisposable
    {
        public readonly TempDir Dir = new();
        public readonly FakeScanner Scanner = new();
        public readonly FakeStreams Streams = new();
        public readonly RecordingSession Session;
        public readonly List<RecorderStatus> States = [];
        public readonly List<TargetInfo?> Targets = [];
        public readonly List<RecorderWarning> Warnings = [];

        public Harness(int watchdogTicks = 5, TimeSpan? stallTimeout = null, Func<string?>? spaceCheck = null)
        {
            Session = new RecordingSession(Options(Dir, watchdogTicks, stallTimeout, spaceCheck), Scanner, Streams);
            Session.StateChanged += (_, s) => States.Add(s);
            Session.TargetChanged += (_, t) => Targets.Add(t);
            Session.Warning += (_, w) => Warnings.Add(w);
        }

        public static RecordingOptions Options(TempDir dir, int watchdogTicks = 5, TimeSpan? stallTimeout = null, Func<string?>? spaceCheck = null) => new()
        {
            Directory = dir.File("session"),
            TargetProcessName = "Player",
            PollInterval = Timeout.InfiniteTimeSpan,
            UseLowLatencyGc = false,
            WatchdogTicks = watchdogTicks,
            StallTimeout = stallTimeout ?? TimeSpan.FromSeconds(3),
            SpaceCheck = spaceCheck,
            SpaceCheckInterval = TimeSpan.Zero,
        };

        /// <summary>Waits long enough that a tick counts for the most it can towards a stall (half the timeout).</summary>
        public void QuietTick(int ms = 200)
        {
            Thread.Sleep(ms);
            Session.Tick();
        }

        public void WaitForPackets(long count) => Wait.Until(() => Session.Stats.Packets >= count);

        public List<string> EventTypes() =>
            SessionEventLog.ReadAll(Path.Combine(Session.Directory, SessionEventLog.FileName)).Select(e => e["type"]!.GetValue<string>()).ToList();

        public void Dispose()
        {
            Session.Dispose();
            Dir.Dispose();
        }
    }

    private static TargetScan One(int pid, SessionActivity state = SessionActivity.Active, float meter = 0f, float volume = 1f, bool muted = false) =>
        new([new ProcessCandidate(pid, T0.AddSeconds(pid), "Player.exe")],
            state == SessionActivity.None ? [] : [new AudioSessionInfo(pid, "Speakers", state, volume, muted, meter)]);

    [Fact]
    public void WaitsForTheTargetThenCapturesIt()
    {
        using var h = new Harness();
        h.Session.Start();
        Assert.Equal(RecorderState.WaitingForTarget, h.Session.State);
        h.Session.Tick();
        Assert.Empty(h.Streams.Created);

        h.Scanner.Next = One(100);
        h.Session.Tick();
        Assert.Equal(RecorderState.Capturing, h.Session.State);
        var stream = Assert.Single(h.Streams.Created);
        Assert.Equal(100, stream.ProcessId);
        Assert.Equal(0, stream.Stream);
        Assert.Equal(100, h.Session.Target?.ProcessId);

        stream.Emit(20, 5000);
        var manifest = h.Session.Stop();

        Assert.Equal(RecorderState.Stopped, h.Session.State);
        Assert.True(manifest.Complete);
        Assert.Equal(20 * 441, manifest.Frames);
        var summary = Assert.Single(manifest.Streams);
        Assert.Equal(100, summary.ProcessId);
        Assert.Equal("recording stopped", summary.StopDetail);
        Assert.Equal("recording stopped", stream.StopReason);
        Assert.True(stream.Disposed);

        var saved = SessionManifest.Load(Path.Combine(h.Session.Directory, SessionManifest.FileName));
        Assert.True(saved.Complete);
        Assert.Equal(manifest.Frames, saved.Frames);
        Assert.Equal("Player.exe", saved.TargetProcessName);
        Assert.Same(manifest, h.Session.Stop());
        Assert.Equal(
            [RecorderState.WaitingForTarget, RecorderState.Capturing, RecorderState.Stopped],
            h.States.Select(s => s.State));
    }

    [Fact]
    public void FollowsTheTargetToANewProcess()
    {
        using var h = new Harness();
        h.Session.Start();
        h.Scanner.Next = One(100);
        h.Session.Tick();
        h.Streams.Created[0].Emit(5, 1000);

        // The app restarted: its audio process has a new PID.
        h.Scanner.Next = One(200);
        h.Session.Tick();

        Assert.Equal(2, h.Streams.Created.Count);
        Assert.Equal("target changed to PID 200", h.Streams.Created[0].StopReason);
        Assert.Equal(200, h.Streams.Created[1].ProcessId);
        Assert.Equal(1, h.Streams.Created[1].Stream);
        Assert.Equal([100, 200], h.Targets.Select(t => t!.ProcessId));

        h.Streams.Created[1].Emit(5, 1000);
        var manifest = h.Session.Stop();
        Assert.Equal(2, manifest.Streams.Count);
        Assert.Equal(5 * 441, manifest.Streams[1].FirstFrame);
        Assert.Equal(10 * 441, manifest.Frames);

        var types = h.EventTypes();
        Assert.Equal("session-started", types[0]);
        Assert.Equal(2, types.Count(t => t == "target-found"));
        Assert.Equal(1, types.Count(t => t == "target-lost"));
        Assert.Equal(2, types.Count(t => t == "stream-started"));
        Assert.Equal(2, types.Count(t => t == "stream-stopped"));
        Assert.Equal("session-stopped", types[^1]);
    }

    [Fact]
    public void StopsCapturingWhenTheTargetExitsAndResumesWhenItReturns()
    {
        using var h = new Harness();
        h.Session.Start();
        h.Scanner.Next = One(100);
        h.Session.Tick();

        h.Scanner.Next = TargetScan.Empty;
        h.Session.Tick();
        Assert.Equal(RecorderState.WaitingForTarget, h.Session.State);
        Assert.Null(h.Session.Target);
        Assert.Null(h.Targets[^1]);
        Assert.Equal("target exited", h.Streams.Created[0].StopReason);
        h.Session.Tick();
        Assert.Single(h.Streams.Created);

        h.Scanner.Next = One(300);
        h.Session.Tick();
        Assert.Equal(RecorderState.Capturing, h.Session.State);
        Assert.Equal(300, h.Streams.Created[1].ProcessId);
    }

    [Fact]
    public void RestartsAStreamThatFailed()
    {
        using var h = new Harness();
        h.Session.Start();
        h.Scanner.Next = One(100);
        h.Session.Tick();
        h.Streams.Created[0].Fail("GetBuffer failed: AUDCLNT_E_DEVICE_INVALIDATED");
        h.Session.Tick();

        Assert.Equal(2, h.Streams.Created.Count);
        Assert.True(h.Streams.Created[0].Disposed);
        Assert.Equal(100, h.Streams.Created[1].ProcessId);
        Assert.Equal(1, h.Streams.Created[1].Stream);
        Assert.Equal(RecorderState.Capturing, h.Session.State);

        var manifest = h.Session.Stop();
        Assert.Contains(manifest.Errors, e => e.Contains("AUDCLNT_E_DEVICE_INVALIDATED"));
        Assert.Equal("failed", manifest.Streams[0].StopReason);
    }

    [Fact]
    public void RetriesWhenTheCaptureCannotStart()
    {
        using var h = new Harness();
        h.Streams.FailNextStarts = 1;
        h.Session.Start();
        h.Scanner.Next = One(100);
        h.Session.Tick();
        Assert.Equal(RecorderState.Retrying, h.Session.State);
        Assert.Single(h.Streams.Created);

        h.Session.Tick();
        Assert.Single(h.Streams.Created); // it waits a second before trying again

        Thread.Sleep(1100);
        h.Session.Tick();
        Assert.Equal(2, h.Streams.Created.Count);
        Assert.Equal(RecorderState.Capturing, h.Session.State);
        Assert.Equal(0, h.Streams.Created[1].Stream); // a failed start doesn't use up a stream number

        var manifest = h.Session.Stop();
        Assert.Contains(manifest.Errors, e => e.Contains("activation failed"));
        Assert.Contains("stream-start-failed", h.EventTypes());
    }

    [Fact]
    public void WarnsWhenCaptureIsSilentWhileTheTargetPlays()
    {
        using var h = new Harness(watchdogTicks: 3);
        h.Session.Start();
        h.Scanner.Next = One(100, meter: 0.5f);
        h.Session.Tick();
        var stream = h.Streams.Created[0];
        for (int i = 1; i <= 3; i++)
        {
            stream.Emit(10, 0);
            h.WaitForPackets(10 * i);
            h.Session.Tick();
        }

        var warning = Assert.Single(h.Warnings);
        Assert.Equal(RecorderWarningKind.SilentWhilePlaying, warning.Kind);
        Assert.Contains("Don't look for a workaround", warning.Message);
        Assert.Contains(warning.Message, h.Session.Stop().Warnings);
    }

    [Fact]
    public void NoWarningWhileAudioIsCaptured()
    {
        using var h = new Harness(watchdogTicks: 3);
        h.Session.Start();
        h.Scanner.Next = One(100, meter: 0.5f);
        h.Session.Tick();
        for (int i = 1; i <= 5; i++)
        {
            h.Streams.Created[0].Emit(10, 3000);
            h.WaitForPackets(10 * i);
            h.Session.Tick();
        }
        Assert.Empty(h.Warnings);
    }

    [Theory]
    [InlineData(0.5f, false, RecorderWarningKind.MixerVolumeBelowFull, "50%")]
    [InlineData(1.0f, true, RecorderWarningKind.MutedInMixer, "muted")]
    [InlineData(0.0f, false, RecorderWarningKind.MutedInMixer, "0%")]
    public void WarnsOnceAboutTheMixer(float volume, bool muted, RecorderWarningKind kind, string text)
    {
        using var h = new Harness();
        h.Session.Start();
        h.Scanner.Next = One(100, volume: volume, muted: muted);
        h.Session.Tick();
        h.Session.Tick();

        var warning = Assert.Single(h.Warnings);
        Assert.Equal(kind, warning.Kind);
        Assert.Contains(text, warning.Message);
    }

    [Fact]
    public void AScanFailureWarnsOnceAndTheNextScanRecovers()
    {
        using var h = new Harness();
        h.Session.Start();
        h.Scanner.Throw = new InvalidOperationException("the audio service isn't running");
        h.Session.Tick();
        h.Session.Tick();
        Assert.Equal(RecorderWarningKind.ScanFailed, Assert.Single(h.Warnings).Kind);

        h.Scanner.Throw = null;
        h.Scanner.Next = One(100);
        h.Session.Tick();
        Assert.Equal(RecorderState.Capturing, h.Session.State);
    }

    [Fact]
    public void AWriteFailureFaultsTheSession()
    {
        using var h = new Harness();
        h.Session.Start();
        Directory.CreateDirectory(Path.Combine(h.Session.Directory, "chunk-0001.wav"));
        h.Scanner.Next = One(100);
        h.Session.Tick();
        h.Streams.Created[0].Emit(1, 1000);
        Wait.Until(() =>
        {
            h.Session.Tick();
            return h.Session.State == RecorderState.Faulted;
        });

        Assert.Equal("writing failed", h.Streams.Created[0].StopReason);
        var manifest = h.Session.Stop();
        Assert.False(manifest.Complete);
        Assert.Contains(manifest.Errors, e => e.StartsWith("Writing the recording failed", StringComparison.Ordinal));
    }

    [Fact]
    public void RestartsAStreamThatDeliversNothing()
    {
        // Each quiet tick adds at most half the 300 ms timeout, so a stall takes two of them.
        using var h = new Harness(stallTimeout: TimeSpan.FromMilliseconds(300));
        h.Session.Start();
        h.Scanner.Next = One(100);
        h.Session.Tick();
        h.QuietTick();
        Assert.Single(h.Streams.Created);

        h.QuietTick();
        Assert.Equal(2, h.Streams.Created.Count);
        Assert.StartsWith("no audio for", h.Streams.Created[0].StopReason);
        Assert.True(h.Streams.Created[1].IsRunning);
        Assert.Equal(RecorderState.Capturing, h.Session.State);

        var manifest = h.Session.Stop();
        Assert.Contains(manifest.Errors, e => e.Contains("delivered no audio"));
        Assert.Contains("stream-stalled", h.EventTypes());
    }

    [Fact]
    public void LeavesAStreamThatDeliversAlone()
    {
        using var h = new Harness(stallTimeout: TimeSpan.FromMilliseconds(300));
        h.Session.Start();
        h.Scanner.Next = One(100);
        h.Session.Tick();
        for (int i = 1; i <= 5; i++)
        {
            h.Streams.Created[0].Emit(1, 0); // silence still comes in packets
            h.QuietTick();
        }
        Assert.Single(h.Streams.Created);
        Assert.Empty(h.Session.Stop().Errors);
    }

    [Fact]
    public void BacksOffWhileTheNewStreamStallsToo()
    {
        using var h = new Harness(stallTimeout: TimeSpan.FromMilliseconds(300));
        h.Session.Start();
        h.Scanner.Next = One(100);
        h.Session.Tick();
        h.QuietTick();
        h.QuietTick();
        Assert.Equal(2, h.Streams.Created.Count);

        // The limit has doubled to 600 ms: three quiet ticks (450 ms) aren't enough, the fourth is.
        for (int i = 0; i < 3; i++) h.QuietTick();
        Assert.Equal(2, h.Streams.Created.Count);
        h.QuietTick();
        Assert.Equal(3, h.Streams.Created.Count);

        // Packets again: the episode ends and the limit is back to 300 ms.
        h.Streams.Created[2].Emit(1, 0);
        h.Session.Tick();
        h.QuietTick();
        h.QuietTick();
        Assert.Equal(4, h.Streams.Created.Count);

        var manifest = h.Session.Stop();
        Assert.Equal(2, manifest.Errors.Count(e => e.Contains("delivered no audio"))); // one per episode
        Assert.Contains("stall-ended", h.EventTypes());
    }

    [Fact]
    public void RestartsTheCaptureOnRequest()
    {
        using var h = new Harness();
        h.Session.Start();
        h.Scanner.Next = One(100);
        h.Session.Tick();
        h.Streams.Created[0].Emit(5, 1000);

        h.Session.RestartCapture("Windows woke from sleep");
        h.Session.Tick();
        Assert.Equal(2, h.Streams.Created.Count);
        Assert.Equal("Windows woke from sleep", h.Streams.Created[0].StopReason);
        Assert.Equal(1, h.Streams.Created[1].Stream);

        h.Session.Tick(); // the request was used up
        Assert.Equal(2, h.Streams.Created.Count);
        h.Session.Note("power-resume");
        var manifest = h.Session.Stop();
        Assert.Empty(manifest.Errors);
        var types = h.EventTypes();
        Assert.Contains("capture-restart", types);
        Assert.Contains("power-resume", types);
    }

    [Fact]
    public void FaultsWhenTheSpaceCheckSaysSo()
    {
        string? problem = null;
        using var h = new Harness(spaceCheck: () => problem);
        h.Session.Start();
        h.Scanner.Next = One(100);
        h.Session.Tick();
        Assert.Equal(RecorderState.Capturing, h.Session.State);

        problem = "Only 280 MB is left on D:\\, so recording stopped to leave room for the songs.";
        h.Session.Tick();
        Assert.Equal(RecorderState.Faulted, h.Session.State);
        Assert.Equal(problem, h.States[^1].Detail);
        Assert.Equal("the disk is nearly full", h.Streams.Created[0].StopReason);
        Assert.Contains(problem, h.Session.Stop().Errors);
    }

    [Fact]
    public void ASpaceCheckThatFailsDoesNotStopTheRecording()
    {
        using var h = new Harness(spaceCheck: () => throw new IOException("the share is offline"));
        h.Session.Start();
        h.Scanner.Next = One(100);
        h.Session.Tick();
        h.Session.Tick();
        Assert.Equal(RecorderState.Capturing, h.Session.State);
        h.Session.Stop();
        Assert.Single(h.EventTypes(), t => t == "space-check-failed");
    }

    [Fact]
    public void ASessionStartsOnceAndNeverReusesAFolder()
    {
        using var dir = new TempDir();
        using (var first = new RecordingSession(Harness.Options(dir), new FakeScanner(), new FakeStreams()))
        {
            Assert.Throws<InvalidOperationException>(() => first.Stop());
            first.Start();
            Assert.Throws<InvalidOperationException>(() => first.Start());
        }
        using var second = new RecordingSession(Harness.Options(dir), new FakeScanner(), new FakeStreams());
        Assert.Throws<InvalidOperationException>(() => second.Start());
    }
}
