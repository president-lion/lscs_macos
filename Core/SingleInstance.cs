using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Text;

namespace Lightspeed.Core;

/// <summary>One Lightspeed per user session. Two would share a profile
/// - the settings documents, an Organizer system's lock, the installed
/// programs - and with the window able to hide in the system tray,
/// starting it again while it runs is the ordinary case, not a
/// mistake. The first process holds a named mutex and listens on a
/// pipe; a later one hands its command line over
/// (<see cref="LaunchArguments"/>) and leaves, and the first comes
/// forward and opens what it was given
/// (<see cref="Shell.OpenFromOutside"/>). Debug and Release shells
/// share the profile, so they share the name: a build started while
/// an installed shell runs hands over to it.</summary>
public sealed class SingleInstance : IDisposable
{
    /// <summary>The name the real shell claims.</summary>
    public const string DefaultName = "CalmComputers.Lightspeed";

    private readonly Mutex _mutex;
    private readonly string _name;
    private readonly ConcurrentQueue<IReadOnlyList<string>> _launches = new();
    private readonly CancellationTokenSource _stop = new();

    private SingleInstance(Mutex mutex, string name)
    {
        _mutex = mutex;
        _name = name;
        new Thread(Serve) { IsBackground = true, Name = "Lightspeed launches" }.Start();
    }

    /// <summary>Become the instance, or hand the arguments to the one
    /// that already is. Null means this process is not the instance
    /// and should leave: quietly when <paramref name="problem"/> is
    /// null (the hand-over was taken), saying the problem otherwise -
    /// the other process holds the name and did not answer. A holder
    /// on its way out is waited for, and this process takes over.
    /// Call it, and dispose the result, on one thread: the mutex
    /// belongs to the thread that took it.</summary>
    public static SingleInstance? Claim(
        string name, IReadOnlyList<string> arguments, out string? problem,
        int answerMs = 2000, int exitMs = 3000)
    {
        problem = null;
        var mutex = new Mutex(false, @"Local\" + name);
        if (Acquire(mutex, 0))
            return new SingleInstance(mutex, name);
        if (HandOff(name, arguments, answerMs))
        {
            mutex.Dispose();
            return null;
        }
        if (Acquire(mutex, exitMs))
            return new SingleInstance(mutex, name);
        mutex.Dispose();
        problem = "Lightspeed is already running, but it did not answer.";
        return null;
    }

    private static bool Acquire(Mutex mutex, int waitMs)
    {
        try
        {
            return mutex.WaitOne(waitMs);
        }
        catch (AbandonedMutexException)
        {
            // The holder died without letting go; it is ours now.
            return true;
        }
    }

    /// <summary>Give a command line to the running instance. False
    /// when nothing took it within the time.</summary>
    public static bool HandOff(string name, IReadOnlyList<string> arguments, int timeoutMs)
    {
        try
        {
            using var client = new NamedPipeClientStream(
                ".", PipeName(name), PipeDirection.Out, PipeOptions.CurrentUserOnly);
            client.Connect(timeoutMs);
            // Windows lets a window come forward on its own only for
            // the process the user just started - this one. Passing
            // that on is what lets the running instance raise itself.
            if (OperatingSystem.IsWindows())
                AllowSetForegroundWindow(AnyProcess);
            using var writer = new StreamWriter(client, new UTF8Encoding(false));
            foreach (var argument in arguments)
                if (!argument.Contains('\n') && !argument.Contains('\r'))
                    writer.WriteLine(argument);
            return true;
        }
        catch (Exception e) when (e is TimeoutException or IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    /// <summary>The next command line another launch handed over, or
    /// null. Empty for a launch with no arguments, which only asks for
    /// the window. Any thread.</summary>
    public IReadOnlyList<string>? Take() =>
        _launches.TryDequeue(out var launch) ? launch : null;

    /// <summary>Pipes are named machine-wide, so the name carries the
    /// user and the session; the pipe itself admits only the user. On
    /// macOS a pipe is a Unix domain socket, whose path may be no longer
    /// than 104 bytes, and .NET would put it in the user's temporary
    /// folder, itself about fifty: there the name is a short hash of the
    /// same parts, as a path in that folder, which is the user's
    /// own.</summary>
    private static string PipeName(string name)
    {
        using var process = Process.GetCurrentProcess();
        var full = $"{name}.{Environment.UserName}.{process.SessionId}";
        if (OperatingSystem.IsWindows())
            return full;
        var hash = Convert.ToHexString(
            System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes(full)), 0, 8);
        return Path.Combine(Path.GetTempPath(), $"lightspeed-{hash}");
    }

    private void Serve()
    {
        while (!_stop.IsCancellationRequested)
        {
            try
            {
                using var server = new NamedPipeServerStream(
                    PipeName(_name), PipeDirection.In, 1, PipeTransmissionMode.Byte,
                    PipeOptions.CurrentUserOnly | PipeOptions.Asynchronous);
                server.WaitForConnectionAsync(_stop.Token).GetAwaiter().GetResult();
                // A client that connects and says nothing must not
                // hold the door against the next one.
                using var limit = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token);
                limit.CancelAfter(5000);
                using var reader = new StreamReader(server, Encoding.UTF8);
                var text = reader.ReadToEndAsync(limit.Token).GetAwaiter().GetResult();
                _launches.Enqueue(text.Split('\n')
                    .Select(line => line.TrimEnd('\r'))
                    .Where(line => line.Length > 0)
                    .ToList());
            }
            catch (OperationCanceledException)
            {
                if (_stop.IsCancellationRequested)
                    return;
            }
            catch (IOException)
            {
                // A client that left mid-sentence; listen again.
            }
            catch (Exception)
            {
                // The pipe could not be made. Launches go unanswered,
                // and the second process says so; retrying at once
                // would spin.
                if (_stop.Token.WaitHandle.WaitOne(1000))
                    return;
            }
        }
    }

    public void Dispose()
    {
        _stop.Cancel();
        try
        {
            _mutex.ReleaseMutex();
        }
        catch (ApplicationException)
        {
            // Not this thread's to release; the handle closing frees it.
        }
        _mutex.Dispose();
    }

    private const uint AnyProcess = uint.MaxValue;

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool AllowSetForegroundWindow(uint processId);
}
