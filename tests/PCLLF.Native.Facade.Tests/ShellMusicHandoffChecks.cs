extern alias classicPresentation;
using PCLCS;
using PCLLF.Presentation.Shell;
using ClassicMusicHost = classicPresentation::PCLLF.Presentation.Shell.MusicHost;
using ClassicMusicRuntime = classicPresentation::PCLLF.Presentation.Shell.MusicRuntime;

namespace PCLLF.Native.Facade.Tests;

internal static class ShellMusicHandoffChecks {
    internal static void Run(FixtureEnvironment environment) {
        string path = Path.Combine(environment.Root, "music-handoff.wav");
        File.WriteAllBytes(path, []);
        var (position, duration) = (TimeSpan.FromSeconds(13), TimeSpan.FromSeconds(180));
        string[] tracks = [path, "second.wav", "third.wav"];
        string[] queue = ["third.wav", "second.wav"];
        string[] history = ["second.wav"];
        var saved = new ShellMusicSnapshot(path, position, duration, ShellMusicState.Pause, tracks, queue, history, Task.CompletedTask);
        var modern = new Transport();
        var classic = new Transport();
        var modernRuntime = new MusicRuntime(new MusicHost {
            All = () => modern.All, SetAll = value => modern.All = value,
            Waiting = () => modern.Queue, SetWaiting = value => modern.Queue = value,
            Playback = () => modern.Player, SetPlayback = value => modern.Player = value,
            Ui = _ => { }, Thread = work => work(), StartThread = (work, _, _) => modern.Workers.Enqueue(work)
        });
        var classicRuntime = new ClassicMusicRuntime(new ClassicMusicHost {
            All = () => classic.All, SetAll = value => classic.All = value,
            Waiting = () => classic.Queue, SetWaiting = value => classic.Queue = value,
            Playback = () => classic.Player, SetPlayback = value => classic.Player = value,
            Ui = _ => { }, Thread = work => work(), StartThread = (work, _, _) => classic.Workers.Enqueue(work)
        });

        modernRuntime.RestoreShellAudio(saved);
        var leaving = modernRuntime.CaptureShellAudio();
        modernRuntime.SetShellAudioActive(false);
        classicRuntime.RestoreShellAudio(leaving);
        var received = classicRuntime.CaptureShellAudio();
        Native.Check(received.Path == path && received.Position == position && received.Duration == duration &&
                     received.State == ShellMusicState.Pause && received.Tracks.SequenceEqual(tracks) &&
                     received.Queue.SequenceEqual(queue) && received.History.SequenceEqual(history),
            "The classic player lost the paused track, its position or its queue during transfer.");
        Native.Check(!ReferenceEquals(classic.Queue, modern.Queue), "The two playback queues share a mutable list.");
        Native.Check(classicRuntime.Resume() && classicRuntime.CaptureShellAudio().State == ShellMusicState.Play,
            "A user resume while the player is still restoring was ignored.");

        // Switch back before the decoded track can open. Retired requests must release their predecessor
        // without opening the fixture as an audio stream or creating any WaveOut device.
        var returning = classicRuntime.CaptureShellAudio();
        classicRuntime.SetShellAudioActive(false);
        modernRuntime.SetShellAudioActive(true);
        modernRuntime.RestoreShellAudio(returning);
        var reopened = modernRuntime.CaptureShellAudio();
        Native.Check(reopened.State == ShellMusicState.Play && reopened.Position == position &&
                     reopened.Queue.SequenceEqual(queue), "Returning to the workbench restarted or reordered the track.");
        modernRuntime.SetShellAudioActive(false);
        using var started = new ManualResetEventSlim();
        Action targetWorker = classic.Workers.Dequeue();
        Task targetTask = Task.Run(() => { started.Set(); targetWorker(); });
        Native.Check(started.Wait(TimeSpan.FromSeconds(5)) && !targetTask.Wait(30),
            "The target audio worker did not wait for its source to release the device.");
        modern.Workers.Dequeue()();
        Native.Check(targetTask.Wait(TimeSpan.FromSeconds(5)),
            "The retired target worker did not finish when its predecessor released.");
        modern.Workers.Dequeue()();
        Native.Check(reopened.DeviceReleased.IsCompleted && modern.Player is null && classic.Player is null,
            "An inactive shell published a player after the switch was superseded.");

        classicRuntime.SetShellAudioActive(true);
        classicRuntime.RestoreShellAudio(saved with { State = ShellMusicState.Stop });
        Native.Check(classic.Workers.Count == 0 && classicRuntime.CaptureShellAudio().State == ShellMusicState.Stop,
            "A stopped source started playing when the replacement interface loaded.");
        Console.WriteLine("PASS music handoff: both runtimes preserve track, position and queue, retire stale requests and keep stopped audio stopped.");
    }

    private sealed class Transport {
        internal List<string>? All, Queue;
        internal object? Player;
        internal readonly Queue<Action> Workers = new();
    }
}
