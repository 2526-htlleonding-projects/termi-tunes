using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using Core;
using Core.Dto;
using LibVLCSharp.Shared;
using LocalPlayer.Exceptions;

namespace LocalPlayer;

/// <summary>
/// Cross-platform local audio backend.
/// <para>
/// Every CLI command runs in its own short-lived process, so playback has to outlive the process
/// that started it. The backend therefore prefers an external player process (ffplay, aplay,
/// afplay) whose identity is persisted, so later commands can pause, resume or stop it.
/// When no external player is available it falls back to in-process LibVLC; that playback
/// only lasts as long as the process, so the caller must wait for it with
/// <see cref="WaitForInProcessPlaybackAsync"/>.
/// </para>
/// </summary>
public sealed class LocalPlayer : IMusicBackend, IDisposable
{
    private static readonly string ExternalPlayerStateFile = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData, Environment.SpecialFolderOption.Create),
        "termi-tunes",
        "external-player.pid");

    private readonly object _sync = new();
    private LibVLC? _libVlc;
    private MediaPlayer? _player;
    private bool _libVlcUnavailable;
    private bool _inProcessPlayback;
    private Process? _externalPlayer;
    private bool _disposed;

    public Task PlayAsync(Song song, bool loop)
    {
        EnsureNotDisposed();

        if (string.IsNullOrWhiteSpace(song.SourcePath))
        {
            throw new InvalidParameterException(nameof(song.SourcePath));
        }

        if (!File.Exists(song.SourcePath))
        {
            throw new InvalidParameterException($"File not found: {song.SourcePath}");
        }

        var fullPath = Path.GetFullPath(song.SourcePath);

        lock (_sync)
        {
            StopUnlocked();

            var external = TryStartExternalPlayer(fullPath, loop);
            if (external != null)
            {
                _externalPlayer = external;
                PersistExternalPlayer(external);
                return Task.CompletedTask;
            }

            if (!EnsureLibVlc())
            {
                throw new LocalBackendUnavailableException(
                    "No usable local playback backend is available. Install ffplay for full format support.");
            }

            using var media = new Media(_libVlc!, new Uri(fullPath));
            if (loop)
            {
                media.AddOption(":input-repeat=65535");
            }

            if (!_player!.Play(media))
            {
                throw new UnsupportedAudioFormatException($"Could not play local file: {song.SourcePath}");
            }

            _inProcessPlayback = true;
            return Task.CompletedTask;
        }
    }

    /// <summary>
    /// Blocks until in-process (LibVLC) playback ends. Returns at once when playback runs in an
    /// external player process, which keeps playing after this process exits.
    /// </summary>
    public Task WaitForInProcessPlaybackAsync()
    {
        MediaPlayer player;
        lock (_sync)
        {
            if (!_inProcessPlayback || _player == null)
            {
                return Task.CompletedTask;
            }

            player = _player;
        }

        var finished = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        void Done(object? sender, EventArgs e) => finished.TrySetResult();
        player.EndReached += Done;
        player.Stopped += Done;
        player.EncounteredError += Done;

        if (player.State is VLCState.Ended or VLCState.Stopped or VLCState.Error)
        {
            finished.TrySetResult();
        }

        Console.WriteLine("Playing in the foreground (install ffplay for background playback). Press Ctrl+C to stop.");
        return finished.Task.ContinueWith(_ =>
        {
            player.EndReached -= Done;
            player.Stopped -= Done;
            player.EncounteredError -= Done;
        }, TaskScheduler.Default);
    }

    public Task PauseAsync()
    {
        EnsureNotDisposed();

        lock (_sync)
        {
            if (TryGetRunningExternalPlayer(out var external))
            {
                SendSignal(external.Id, "STOP");
                return Task.CompletedTask;
            }

            if (_inProcessPlayback && _player is { State: VLCState.Playing or VLCState.Paused })
            {
                _player.SetPause(true);
                return Task.CompletedTask;
            }

            throw new PlaybackStateException("pause", "stopped");
        }
    }

    public Task ResumeAsync()
    {
        EnsureNotDisposed();

        lock (_sync)
        {
            if (TryGetRunningExternalPlayer(out var external))
            {
                SendSignal(external.Id, "CONT");
                return Task.CompletedTask;
            }

            if (_inProcessPlayback && _player is { State: VLCState.Playing or VLCState.Paused })
            {
                _player.SetPause(false);
                return Task.CompletedTask;
            }

            throw new PlaybackStateException("resume", "stopped");
        }
    }

    public Task StopAsync()
    {
        EnsureNotDisposed();

        lock (_sync)
        {
            StopUnlocked();
            return Task.CompletedTask;
        }
    }

    /// <summary>
    /// Releases this process's resources. An external player keeps running on purpose:
    /// it is stopped by a later stop command, not by the CLI process exiting.
    /// </summary>
    public void Dispose()
    {
        lock (_sync)
        {
            if (_disposed)
            {
                return;
            }

            _player?.Stop();
            _player?.Dispose();
            _libVlc?.Dispose();
            _externalPlayer?.Dispose();
            _externalPlayer = null;
            _disposed = true;
        }
    }

    private bool EnsureLibVlc()
    {
        if (_player != null)
        {
            return true;
        }

        if (_libVlcUnavailable)
        {
            return false;
        }

        try
        {
            LibVLCSharp.Shared.Core.Initialize();
            _libVlc = new LibVLC("--quiet");
            _player = new MediaPlayer(_libVlc);
            return true;
        }
        catch (Exception ex) when (ex is VLCException or DllNotFoundException or TypeInitializationException or BadImageFormatException)
        {
            _libVlc?.Dispose();
            _libVlc = null;
            _player = null;
            _libVlcUnavailable = true;
            return false;
        }
    }

    private void StopUnlocked()
    {
        if (_inProcessPlayback)
        {
            _player?.Stop();
            _inProcessPlayback = false;
        }

        if (TryGetRunningExternalPlayer(out var external))
        {
            external.Kill();
            external.WaitForExit(2000);
        }

        _externalPlayer?.Dispose();
        _externalPlayer = null;
        ClearExternalPlayerState();
    }

    private static Process? TryStartExternalPlayer(string sourcePath, bool loop)
    {
        var isWav = Path.GetExtension(sourcePath).Equals(".wav", StringComparison.OrdinalIgnoreCase);

        if (CommandExists("ffplay"))
        {
            List<string> args = ["-nodisp", "-autoexit", "-loglevel", "error"];
            if (loop)
            {
                args.AddRange(["-loop", "0"]);
            }

            args.Add(sourcePath);
            return StartProcess("ffplay", args);
        }

        // aplay and afplay cannot loop; the song then plays once.
        if (RuntimeInformation.IsOSPlatform(OSPlatform.Linux) && isWav && CommandExists("aplay"))
        {
            return StartProcess("aplay", [sourcePath]);
        }

        if (RuntimeInformation.IsOSPlatform(OSPlatform.OSX) && isWav && CommandExists("afplay"))
        {
            return StartProcess("afplay", [sourcePath]);
        }

        return null;
    }

    private static Process StartProcess(string fileName, IEnumerable<string> arguments)
    {
        var startInfo = new ProcessStartInfo
        {
            FileName = fileName,
            UseShellExecute = false,
            RedirectStandardInput = false,
            RedirectStandardOutput = false,
            RedirectStandardError = false,
            CreateNoWindow = true
        };

        // ArgumentList passes each argument verbatim, so quotes or spaces in paths are safe.
        foreach (var argument in arguments)
        {
            startInfo.ArgumentList.Add(argument);
        }

        var process = new Process { StartInfo = startInfo };
        if (!process.Start())
        {
            throw new LocalBackendUnavailableException($"Could not start local player process: {fileName}");
        }

        return process;
    }

    private static bool CommandExists(string command)
    {
        var checker = RuntimeInformation.IsOSPlatform(OSPlatform.Windows) ? "where" : "which";

        using var process = new Process
        {
            StartInfo = new ProcessStartInfo
            {
                FileName = checker,
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true
            }
        };
        process.StartInfo.ArgumentList.Add(command);

        try
        {
            process.Start();
        }
        catch (Win32Exception)
        {
            return false;
        }

        process.WaitForExit();
        return process.ExitCode == 0;
    }

    private static void SendSignal(int pid, string signal)
    {
        if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
        {
            throw new LocalBackendUnavailableException("Pause/resume signaling is not available for process fallback on Windows.");
        }

        using var process = new Process
        {
            StartInfo = new ProcessStartInfo
            {
                FileName = "kill",
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true
            }
        };
        process.StartInfo.ArgumentList.Add("-s");
        process.StartInfo.ArgumentList.Add(signal);
        process.StartInfo.ArgumentList.Add(pid.ToString());

        process.Start();
        process.WaitForExit();
        if (process.ExitCode != 0)
        {
            var error = process.StandardError.ReadToEnd();
            throw new LocalBackendUnavailableException($"Failed to signal player process ({signal}): {error}");
        }
    }

    /// <summary>
    /// Finds the running external player: the one this process started, or the one recorded in
    /// the state file by an earlier command. A recorded process only counts if its name and start
    /// time still match, so a reused process id never leads to signalling or killing another program.
    /// </summary>
    private bool TryGetRunningExternalPlayer(out Process process)
    {
        if (_externalPlayer is { HasExited: false })
        {
            process = _externalPlayer;
            return true;
        }

        process = null!;
        var recorded = ReadExternalPlayerState();
        if (recorded == null)
        {
            return false;
        }

        Process candidate;
        try
        {
            candidate = Process.GetProcessById(recorded.Value.Pid);
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException)
        {
            ClearExternalPlayerState();
            return false;
        }

        if (candidate.HasExited || !IsSameProcess(candidate, recorded.Value.Name, recorded.Value.StartTicks))
        {
            candidate.Dispose();
            ClearExternalPlayerState();
            return false;
        }

        _externalPlayer?.Dispose();
        _externalPlayer = candidate;
        process = candidate;
        return true;
    }

    private static bool IsSameProcess(Process process, string name, long startTicks)
    {
        try
        {
            if (!string.Equals(process.ProcessName, name, StringComparison.Ordinal))
            {
                return false;
            }

            return Math.Abs(process.StartTime.ToUniversalTime().Ticks - startTicks) < TimeSpan.TicksPerSecond;
        }
        catch (Exception ex) when (ex is InvalidOperationException or Win32Exception or NotSupportedException)
        {
            return false;
        }
    }

    private static (int Pid, string Name, long StartTicks)? ReadExternalPlayerState()
    {
        if (!File.Exists(ExternalPlayerStateFile))
        {
            return null;
        }

        try
        {
            var lines = File.ReadAllLines(ExternalPlayerStateFile);
            if (lines.Length >= 3 &&
                int.TryParse(lines[0].Trim(), out var pid) && pid > 0 &&
                lines[1].Trim().Length > 0 &&
                long.TryParse(lines[2].Trim(), out var startTicks))
            {
                return (pid, lines[1].Trim(), startTicks);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Unreadable state is treated like no state.
        }

        // Older single-line files (pid only) cannot be verified, so they are discarded.
        ClearExternalPlayerState();
        return null;
    }

    private static void PersistExternalPlayer(Process process)
    {
        var directory = Path.GetDirectoryName(ExternalPlayerStateFile);
        if (string.IsNullOrWhiteSpace(directory))
        {
            throw new LocalBackendUnavailableException("Could not persist local player state.");
        }

        string name;
        long startTicks;
        try
        {
            name = process.ProcessName;
            startTicks = process.StartTime.ToUniversalTime().Ticks;
        }
        catch (Exception ex) when (ex is InvalidOperationException or Win32Exception or NotSupportedException)
        {
            // The player exited immediately (e.g. unreadable file); nothing to track.
            return;
        }

        Directory.CreateDirectory(directory);
        File.WriteAllLines(ExternalPlayerStateFile, [process.Id.ToString(), name, startTicks.ToString()]);
    }

    private static void ClearExternalPlayerState()
    {
        if (File.Exists(ExternalPlayerStateFile))
        {
            File.Delete(ExternalPlayerStateFile);
        }
    }

    private void EnsureNotDisposed()
    {
        if (_disposed)
        {
            throw new ObjectDisposedException(nameof(LocalPlayer));
        }
    }
}
