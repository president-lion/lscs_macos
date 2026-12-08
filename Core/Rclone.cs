using System.Runtime.InteropServices;
using System.Diagnostics;
using System.Globalization;
using System.IO.Compression;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;

namespace Lightspeed.Core;

/// <summary>One rclone backend type as its provider metadata
/// describes it: what the add-drive form is generated from.</summary>
public sealed record RcloneProvider(
    string Name, string Description, IReadOnlyList<RcloneOption> Options);

/// <summary>One option of a backend. Examples are the values the
/// backend suggests, each with its help line.</summary>
public sealed record RcloneOption(
    string Name, string Help, bool Required, bool IsPassword, bool Advanced,
    string Type, string Default, IReadOnlyList<(string Value, string Help)> Examples)
{
    /// <summary>The first line of the help, which rclone writes as the
    /// option's title.</summary>
    public string Title
    {
        get
        {
            var cut = Help.IndexOf('\n');
            var line = (cut < 0 ? Help : Help[..cut]).Trim().TrimEnd('.');
            return line.Length > 0 ? line : Name;
        }
    }
}

/// <summary>A question rclone's config asks before a remote is
/// finished: an OAuth backend's browser login, then whatever the
/// backend wants to know once it is logged in (which OneDrive library,
/// whether a Google Drive is a shared one). The answer goes back with
/// the state through <see cref="RcloneHost.AnswerRemote"/>.
/// <paramref name="Exclusive"/> means the option's examples are the
/// only answers; <paramref name="Error"/> is set when the last answer
/// was refused and the same question is being asked again.</summary>
public sealed record RcloneQuestion(string State, RcloneOption Option, bool Exclusive, string Error)
{
    /// <summary>rclone's name for "log in through a browser on this
    /// machine?", which the caller answers for the user.</summary>
    public const string BrowserLogin = "config_is_local";

    /// <summary>"Already have a token - refresh?"</summary>
    public const string RefreshToken = "config_refresh_token";
}

/// <summary>
/// The rclone child process (the repository CLAUDE.md, section 5.7):
/// <c>rclone rcd --rc-serve</c> on a loopback port chosen at start,
/// with a user and password for the session, started on the first
/// remote operation and stopped at dispose. The config file lives in
/// the profile, encrypted by rclone with a password Lightspeed
/// generates once and keeps beside it protected by DPAPI (on macOS, in
/// the login keychain), so nothing
/// is readable at rest and the user never sees a config password.
/// Every call here may block and throws <see cref="DriveException"/>
/// with rclone's own message.
/// </summary>
public sealed class RcloneHost : IDisposable
{
    /// <summary>The current release for this platform: Windows on
    /// x64, or macOS on the Mac's own processor.</summary>
    public static readonly string DownloadUrl = !OperatingSystem.IsMacOS()
        ? "https://downloads.rclone.org/rclone-current-windows-amd64.zip"
        : RuntimeInformation.OSArchitecture == Architecture.Arm64
            ? "https://downloads.rclone.org/rclone-current-osx-arm64.zip"
            : "https://downloads.rclone.org/rclone-current-osx-amd64.zip";

    /// <summary>The program's file name: rclone.exe on Windows.</summary>
    private static readonly string FileName = OperatingSystem.IsWindows() ? "rclone.exe" : "rclone";

    /// <summary>Where else an rclone may be on a Mac: a program started
    /// from the Finder has none of the shell's PATH, and Homebrew puts
    /// one in its own folder.</summary>
    private static readonly string[] MacFolders = { "/opt/homebrew/bin", "/usr/local/bin" };

    private readonly object _lock = new();
    private readonly string? _executable;
    private Process? _process;
    private HttpClient? _client;
    private string _base = "";

    public RcloneHost(string profileDirectory, string? executable = null)
    {
        ProfileDirectory = profileDirectory;
        _executable = executable;
    }

    public string ProfileDirectory { get; }

    /// <summary>Where a downloaded rclone lands: beside its config, in
    /// the profile's rclone folder. An rclone on the PATH is used when
    /// there is none.</summary>
    public string InstallDirectory => ProfileDirectory;

    public string Executable
    {
        get
        {
            if (_executable is not null)
                return _executable;
            var installed = Path.Combine(InstallDirectory, FileName);
            if (File.Exists(installed))
                return installed;
            if (OperatingSystem.IsMacOS())
                foreach (var folder in MacFolders)
                    if (File.Exists(Path.Combine(folder, FileName)))
                        return Path.Combine(folder, FileName);
            return "rclone";
        }
    }

    /// <summary>Whether an rclone can be found: the profile's, or one
    /// on the PATH.</summary>
    public bool IsAvailable
    {
        get
        {
            var exe = Executable;
            if (Path.IsPathRooted(exe))
                return File.Exists(exe);
            var path = Environment.GetEnvironmentVariable("PATH") ?? "";
            foreach (var dir in path.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
                if (File.Exists(Path.Combine(dir, OperatingSystem.IsWindows() ? exe + ".exe" : exe)))
                    return true;
            return false;
        }
    }

    public string ConfigPath => Path.Combine(ProfileDirectory, "rclone.conf");
    private string PasswordPath => Path.Combine(ProfileDirectory, "rclone.pass");

    private const string KeychainService = "CalmComputers.Lightspeed rclone config";

    public bool IsRunning => _process is { HasExited: false };

    /// <summary>Fetch the current rclone release into the profile:
    /// the zip to a .part file, then the program out of it. Blocks;
    /// meant for <see cref="DriveTransfers.Background"/>.</summary>
    public void Download(IProgress<long>? progress, CancellationToken cancellation)
    {
        Directory.CreateDirectory(InstallDirectory);
        var zip = Path.Combine(InstallDirectory, "rclone.zip");
        var part = zip + ".part";
        try
        {
            using var client = new HttpClient { Timeout = Timeout.InfiniteTimeSpan };
            using var response = client.GetAsync(DownloadUrl, HttpCompletionOption.ResponseHeadersRead, cancellation)
                .GetAwaiter().GetResult();
            if (!response.IsSuccessStatusCode)
                throw new DriveException($"The download failed: {(int)response.StatusCode}");
            using (var body = response.Content.ReadAsStream(cancellation))
            using (var file = File.Create(part))
            {
                var chunk = new byte[64 * 1024];
                long total = 0;
                int read;
                while ((read = body.Read(chunk, 0, chunk.Length)) > 0)
                {
                    cancellation.ThrowIfCancellationRequested();
                    file.Write(chunk, 0, read);
                    total += read;
                    progress?.Report(total);
                }
            }
            File.Move(part, zip, overwrite: true);
            using var archive = ZipFile.OpenRead(zip);
            var entry = archive.Entries.FirstOrDefault(e =>
                string.Equals(e.Name, FileName, StringComparison.OrdinalIgnoreCase))
                ?? throw new DriveException($"The download had no {FileName} in it");
            Stop();
            var target = Path.Combine(InstallDirectory, FileName);
            entry.ExtractToFile(target, overwrite: true);
            if (!OperatingSystem.IsWindows())
                File.SetUnixFileMode(target, UnixFileMode.UserRead | UnixFileMode.UserWrite
                    | UnixFileMode.UserExecute | UnixFileMode.GroupRead | UnixFileMode.GroupExecute
                    | UnixFileMode.OtherRead | UnixFileMode.OtherExecute);
        }
        catch (HttpRequestException e)
        {
            throw new DriveException($"The download failed: {e.Message}");
        }
        catch (InvalidDataException)
        {
            throw new DriveException("The download was not a valid archive");
        }
        finally
        {
            if (File.Exists(part))
                File.Delete(part);
            if (File.Exists(zip))
                File.Delete(zip);
        }
    }

    // -- Lifecycle --

    /// <summary>Start rcd if it is not running. Throws when rclone is
    /// missing or does not come up.</summary>
    public void Start()
    {
        lock (_lock)
        {
            if (IsRunning)
                return;
            if (!IsAvailable)
                throw new DriveException("rclone is not installed");
            Directory.CreateDirectory(ProfileDirectory);
            var password = ConfigPassword();
            if (!File.Exists(ConfigPath))
                CreateEncryptedConfig(password);

            var port = FreePort();
            var user = "lightspeed";
            var pass = Convert.ToHexString(RandomNumberGenerator.GetBytes(16));
            var info = new ProcessStartInfo(Executable)
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            };
            foreach (var arg in new[]
            {
                "rcd", "--rc-addr", $"127.0.0.1:{port}", "--rc-user", user, "--rc-pass", pass,
                "--rc-serve", "--config", ConfigPath, "--log-level", "ERROR",
            })
                info.ArgumentList.Add(arg);
            info.Environment["RCLONE_CONFIG_PASS"] = password;
            Process process;
            try
            {
                process = Process.Start(info) ?? throw new DriveException("rclone did not start");
            }
            catch (Exception e) when (e is System.ComponentModel.Win32Exception or InvalidOperationException)
            {
                throw new DriveException($"rclone did not start: {e.Message}");
            }
            // Drain the pipes so a chatty rclone never blocks on them.
            process.OutputDataReceived += (_, _) => { };
            process.ErrorDataReceived += (_, _) => { };
            process.BeginOutputReadLine();
            process.BeginErrorReadLine();

            var client = new HttpClient { Timeout = Timeout.InfiniteTimeSpan };
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue(
                "Basic", Convert.ToBase64String(Encoding.UTF8.GetBytes($"{user}:{pass}")));
            _base = $"http://127.0.0.1:{port}/";
            _client = client;
            _process = process;

            var deadline = DateTime.UtcNow.AddSeconds(15);
            while (true)
            {
                try
                {
                    Call("core/version", new JsonObject(), CancellationToken.None);
                    return;
                }
                catch (DriveException) when (DateTime.UtcNow < deadline && !process.HasExited)
                {
                    Thread.Sleep(100);
                }
                catch (DriveException)
                {
                    Stop();
                    throw new DriveException("rclone did not answer after starting");
                }
            }
        }
    }

    public void Stop()
    {
        lock (_lock)
        {
            if (_process is { } process)
            {
                try
                {
                    if (!process.HasExited)
                        process.Kill();
                }
                catch (Exception e) when (e is InvalidOperationException or System.ComponentModel.Win32Exception)
                {
                }
                process.Dispose();
            }
            _process = null;
            _client?.Dispose();
            _client = null;
        }
    }

    public void Dispose() => Stop();

    private static int FreePort()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        return port;
    }

    /// <summary>The config password: generated once and kept beside
    /// the config, protected for this Windows user; on macOS, kept in
    /// the user's login keychain under the profile's folder
    /// (<see cref="MacKeychain"/>).</summary>
    private string ConfigPassword()
    {
        if (OperatingSystem.IsMacOS())
        {
            if (MacKeychain.Find(KeychainService, ProfileDirectory) is { } kept)
                return Encoding.UTF8.GetString(kept);
            var fresh = Convert.ToHexString(RandomNumberGenerator.GetBytes(24));
            MacKeychain.Add(KeychainService, ProfileDirectory, Encoding.UTF8.GetBytes(fresh));
            return fresh;
        }
        // DPAPI is Windows'; the check is what tells the platform
        // analyzer so.
        if (!OperatingSystem.IsWindows())
            throw new PlatformNotSupportedException("the rclone config password needs Windows data protection");
        if (File.Exists(PasswordPath))
        {
            var protectedBytes = File.ReadAllBytes(PasswordPath);
            return Encoding.UTF8.GetString(
                ProtectedData.Unprotect(protectedBytes, null, DataProtectionScope.CurrentUser));
        }
        var password = Convert.ToHexString(RandomNumberGenerator.GetBytes(24));
        File.WriteAllBytes(PasswordPath,
            ProtectedData.Protect(Encoding.UTF8.GetBytes(password), null, DataProtectionScope.CurrentUser));
        return password;
    }

    /// <summary>rclone's own encryption of a fresh config: its "set
    /// password" command reads the new password twice from stdin.</summary>
    private void CreateEncryptedConfig(string password)
    {
        var info = new ProcessStartInfo(Executable)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        foreach (var arg in new[] { "config", "encryption", "set", "--config", ConfigPath })
            info.ArgumentList.Add(arg);
        using var process = Process.Start(info) ?? throw new DriveException("rclone did not start");
        process.StandardInput.Write(password + "\n" + password + "\n");
        process.StandardInput.Close();
        process.StandardOutput.ReadToEnd();
        process.StandardError.ReadToEnd();
        process.WaitForExit();
        if (process.ExitCode != 0 || !File.Exists(ConfigPath))
            throw new DriveException("rclone could not create its configuration");
    }

    // -- The rc protocol --

    private HttpClient Client
    {
        get
        {
            Start();
            return _client!;
        }
    }

    /// <summary>One rc call. rclone's error field becomes the
    /// exception's message.</summary>
    public JsonObject Call(string path, JsonObject args, CancellationToken cancellation)
    {
        var client = Client;
        using var content = new StringContent(args.ToJsonString(), Encoding.UTF8, "application/json");
        HttpResponseMessage response;
        try
        {
            response = client.PostAsync(_base + path, content, cancellation).GetAwaiter().GetResult();
        }
        catch (HttpRequestException e)
        {
            throw new DriveException($"rclone is not answering: {e.Message}");
        }
        using (response)
        {
            var body = response.Content.ReadAsStringAsync(cancellation).GetAwaiter().GetResult();
            JsonObject? json;
            try
            {
                json = JsonNode.Parse(body) as JsonObject;
            }
            catch (System.Text.Json.JsonException)
            {
                json = null;
            }
            if (!response.IsSuccessStatusCode)
                throw new DriveException(Speakable(json?["error"]?.GetValue<string>() ?? body));
            return json ?? new JsonObject();
        }
    }

    /// <summary>rclone's messages, trimmed to what a listener needs.</summary>
    internal static string Speakable(string message)
    {
        var text = message.Trim();
        if (text.Contains("directory not found", StringComparison.OrdinalIgnoreCase)
            || text.Contains("object not found", StringComparison.OrdinalIgnoreCase)
            || text.Contains("file does not exist", StringComparison.OrdinalIgnoreCase))
            return "Not found";
        if (text.Contains("permission denied", StringComparison.OrdinalIgnoreCase))
            return "Access denied";
        if (text.Contains("connection refused", StringComparison.OrdinalIgnoreCase)
            || text.Contains("no such host", StringComparison.OrdinalIgnoreCase)
            || text.Contains("i/o timeout", StringComparison.OrdinalIgnoreCase))
            return "Could not reach the server";
        if (text.Contains("unable to authenticate", StringComparison.OrdinalIgnoreCase)
            || text.Contains("authentication failed", StringComparison.OrdinalIgnoreCase))
            return "The server refused the login";
        // The last colon-separated clause is the operative one.
        var cut = text.LastIndexOf(": ", StringComparison.Ordinal);
        if (cut >= 0 && cut + 2 < text.Length)
            text = text[(cut + 2)..];
        return text.TrimEnd('.');
    }

    /// <summary>A file's bytes over rcd's file serving, streamed.</summary>
    public Stream Open(string fs, string remote, CancellationToken cancellation)
    {
        var client = Client;
        var url = _base + "[" + Uri.EscapeDataString(fs) + "]/" + string.Join('/',
            remote.Split('/').Select(Uri.EscapeDataString));
        HttpResponseMessage response;
        try
        {
            response = client.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, cancellation)
                .GetAwaiter().GetResult();
        }
        catch (HttpRequestException e)
        {
            throw new DriveException($"rclone is not answering: {e.Message}");
        }
        if (!response.IsSuccessStatusCode)
        {
            var body = response.Content.ReadAsStringAsync(cancellation).GetAwaiter().GetResult();
            response.Dispose();
            var json = JsonNode.Parse(body) as JsonObject;
            throw new DriveException(Speakable(json?["error"]?.GetValue<string>() ?? body));
        }
        return response.Content.ReadAsStream(cancellation);
    }

    /// <summary>Upload one local file into a remote directory under a
    /// name, as multipart form data.</summary>
    public void Upload(string fs, string remoteDirectory, string localPath, string name,
        CancellationToken cancellation)
    {
        var client = Client;
        using var form = new MultipartFormDataContent();
        using var file = File.OpenRead(localPath);
        var part = new StreamContent(file);
        part.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
        form.Add(part, "file0", name);
        var url = _base + "operations/uploadfile?fs=" + Uri.EscapeDataString(fs)
            + "&remote=" + Uri.EscapeDataString(remoteDirectory);
        HttpResponseMessage response;
        try
        {
            response = client.PostAsync(url, form, cancellation).GetAwaiter().GetResult();
        }
        catch (HttpRequestException e)
        {
            throw new DriveException($"rclone is not answering: {e.Message}");
        }
        using (response)
        {
            if (response.IsSuccessStatusCode)
                return;
            var body = response.Content.ReadAsStringAsync(cancellation).GetAwaiter().GetResult();
            var json = JsonNode.Parse(body) as JsonObject;
            throw new DriveException(Speakable(json?["error"]?.GetValue<string>() ?? body));
        }
    }

    /// <summary>Run an rc call as an async job, reporting bytes moved
    /// and stopping it on cancel.</summary>
    public void RunJob(string path, JsonObject args, IProgress<long>? progress,
        CancellationToken cancellation)
    {
        args["_async"] = true;
        var started = Call(path, args, CancellationToken.None);
        var jobId = started["jobid"]?.GetValue<long>() ?? throw new DriveException("rclone gave no job id");
        while (true)
        {
            if (cancellation.IsCancellationRequested)
            {
                try
                {
                    Call("job/stop", new JsonObject { ["jobid"] = jobId }, CancellationToken.None);
                }
                catch (DriveException)
                {
                }
                throw new OperationCanceledException(cancellation);
            }
            var status = Call("job/status", new JsonObject { ["jobid"] = jobId }, CancellationToken.None);
            if (status["finished"]?.GetValue<bool>() == true)
            {
                var error = status["error"]?.GetValue<string>() ?? "";
                if (error.Length > 0)
                    throw new DriveException(Speakable(error));
                return;
            }
            if (progress is not null)
            {
                try
                {
                    var stats = Call("core/stats", new JsonObject { ["group"] = $"job/{jobId}" },
                        CancellationToken.None);
                    if (stats["bytes"]?.GetValue<long>() is { } bytes)
                        progress.Report(bytes);
                }
                catch (DriveException)
                {
                }
            }
            Thread.Sleep(100);
        }
    }

    // -- Configuration --

    /// <summary>The backends rclone offers, with their options, for
    /// the add-drive form. Hidden providers are left out.</summary>
    public IReadOnlyList<RcloneProvider> Providers()
    {
        var json = Call("config/providers", new JsonObject(), CancellationToken.None);
        var result = new List<RcloneProvider>();
        foreach (var node in json["providers"] as JsonArray ?? new JsonArray())
        {
            if (node is not JsonObject p)
                continue;
            // A boolean here, a number on an option.
            if (p["Hide"] is JsonValue hide
                && (hide.TryGetValue<bool>(out var hidden) ? hidden : hide.TryGetValue<int>(out var code) && code != 0))
                continue;
            var options = new List<RcloneOption>();
            foreach (var o in p["Options"] as JsonArray ?? new JsonArray())
                if (o is JsonObject option)
                    options.Add(Option(option));
            result.Add(new RcloneProvider(
                p["Name"]?.GetValue<string>() ?? "",
                p["Description"]?.GetValue<string>() ?? "",
                options));
        }
        return result;
    }

    private static RcloneOption Option(JsonObject option)
    {
        var examples = new List<(string, string)>();
        foreach (var e in option["Examples"] as JsonArray ?? new JsonArray())
            if (e is JsonObject example)
                examples.Add((example["Value"]?.GetValue<string>() ?? "",
                    example["Help"]?.GetValue<string>() ?? ""));
        return new RcloneOption(
            option["Name"]?.GetValue<string>() ?? "",
            option["Help"]?.GetValue<string>() ?? "",
            option["Required"]?.GetValue<bool>() ?? false,
            option["IsPassword"]?.GetValue<bool>() ?? false,
            option["Advanced"]?.GetValue<bool>() ?? false,
            option["Type"]?.GetValue<string>() ?? "string",
            option["DefaultStr"]?.GetValue<string>() ?? "",
            examples);
    }

    /// <summary>What a config call answered: null when the remote is
    /// finished, the next question when rclone stopped to ask one.
    /// A refused answer comes back as the state and the error with no
    /// option: the question just answered, asked again.</summary>
    private static RcloneQuestion? Question(JsonObject json, RcloneQuestion? answered = null)
    {
        var state = json["State"]?.GetValue<string>() ?? "";
        if (state.Length == 0)
            return null;
        var error = (json["Error"]?.GetValue<string>() ?? "").Trim();
        if (json["Option"] is JsonObject option)
            return new RcloneQuestion(state, Option(option),
                option["Exclusive"]?.GetValue<bool>() ?? false, error);
        if (answered is not null)
            return answered with { State = state, Error = error.Length > 0 ? error : "That answer was refused" };
        throw new DriveException(error.Length > 0 ? Speakable(error) : "rclone stopped without a question");
    }

    /// <summary>Create a remote in rclone's config. Password options
    /// are obscured on the way in, as rclone's own wizard does. The
    /// remote is in the config from this call on, finished or not: a
    /// question returned means it is not usable until the questions
    /// run out, and a caller that gives up deletes it.</summary>
    public RcloneQuestion? CreateRemote(string name, string type, IReadOnlyDictionary<string, string> parameters)
    {
        var args = new JsonObject
        {
            ["name"] = name,
            ["type"] = type,
            ["parameters"] = new JsonObject(parameters.Select(
                kv => new KeyValuePair<string, JsonNode?>(kv.Key, kv.Value))),
            ["opt"] = new JsonObject { ["obscure"] = true, ["nonInteractive"] = true },
        };
        return Question(Call("config/create", args, CancellationToken.None));
    }

    /// <summary>Answer a question and get the next, or null when the
    /// remote is finished. Answering <see cref="RcloneQuestion.BrowserLogin"/>
    /// with "true" makes rclone open the browser and holds this call
    /// until the login comes back, so it belongs on a worker. rclone
    /// does not watch the request while it waits: cancelling ends the
    /// call here, and the caller <see cref="Stop"/>s the host to take
    /// rclone's login listener down with it.</summary>
    public RcloneQuestion? AnswerRemote(string name, RcloneQuestion question, string answer,
        CancellationToken cancellation)
    {
        var args = new JsonObject
        {
            ["name"] = name,
            ["parameters"] = new JsonObject(),
            ["opt"] = new JsonObject
            {
                ["obscure"] = true,
                ["nonInteractive"] = true,
                ["continue"] = true,
                ["state"] = question.State,
                ["result"] = answer,
            },
        };
        return Question(Call("config/update", args, cancellation), question);
    }

    public void DeleteRemote(string name) =>
        Call("config/delete", new JsonObject { ["name"] = name }, CancellationToken.None);

    /// <summary>A remote's parameters as rclone's config holds them -
    /// passwords obscured, so they are for prefilling the other
    /// fields, never for showing a password back.</summary>
    public IReadOnlyDictionary<string, string> GetRemote(string name)
    {
        var json = Call("config/get", new JsonObject { ["name"] = name }, CancellationToken.None);
        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (key, value) in json)
            if (value is JsonValue v && v.TryGetValue<string>(out var text))
                result[key] = text;
        return result;
    }

    /// <summary>Change some of a remote's parameters, the rest kept.
    /// Password options are obscured on the way in. An OAuth backend
    /// answers with its login question, as at create; the parameters
    /// are saved by then, and no parameters at all is how to log in
    /// again.</summary>
    public RcloneQuestion? UpdateRemote(string name, IReadOnlyDictionary<string, string> parameters)
    {
        var args = new JsonObject
        {
            ["name"] = name,
            ["parameters"] = new JsonObject(parameters.Select(
                kv => new KeyValuePair<string, JsonNode?>(kv.Key, kv.Value))),
            ["opt"] = new JsonObject { ["obscure"] = true, ["nonInteractive"] = true },
        };
        return Question(Call("config/update", args, CancellationToken.None));
    }

    /// <summary>The names in rclone's config.</summary>
    public IReadOnlyList<string> RemoteNames()
    {
        var json = Call("config/listremotes", new JsonObject(), CancellationToken.None);
        return (json["remotes"] as JsonArray ?? new JsonArray())
            .Select(n => n?.GetValue<string>() ?? "").Where(n => n.Length > 0).ToList();
    }
}

/// <summary>One rclone remote as a drive. Paths arrive as
/// <c>name:/a/b</c>; rclone wants <c>name:</c> as the fs and
/// <c>a/b</c> as the remote.</summary>
public sealed class RcloneDrive : IDrive
{
    private readonly RcloneHost _host;
    private readonly RemoteDriveSettings _settings;

    public RcloneDrive(RcloneHost host, RemoteDriveSettings settings)
    {
        _host = host;
        _settings = settings;
    }

    public string Name => _settings.Name;
    public string Label => _settings.Provider.Length > 0 ? $"{Name}, {_settings.Provider}" : Name;
    public string Root => Name + ":/";
    public bool IsLocal => false;
    public int DialogAfterMs => _settings.DialogAfterMs;
    public int TimeoutMs => _settings.TimeoutMs;

    private string Fs => Name + ":";

    /// <summary>The path relative to the remote's root, forward
    /// slashes, no leading or trailing slash.</summary>
    internal string Rel(string path)
    {
        var name = Drives.DriveName(path);
        if (name is not null && string.Equals(name, Name, StringComparison.OrdinalIgnoreCase))
            path = path[(name.Length + 1)..];
        return path.Replace('\\', '/').Trim('/');
    }

    private static DriveEntry Entry(JsonObject item)
    {
        var isDir = item["IsDir"]?.GetValue<bool>() ?? false;
        var size = item["Size"]?.GetValue<long>() ?? -1;
        DateTime? modified = null;
        if (item["ModTime"]?.GetValue<string>() is { } stamp
            && DateTime.TryParse(stamp, CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal, out var parsed))
            modified = parsed;
        return new DriveEntry(item["Name"]?.GetValue<string>() ?? "", isDir,
            isDir || size < 0 ? null : size, modified);
    }

    public IReadOnlyList<DriveEntry> List(string directory, CancellationToken cancellation)
    {
        var json = _host.Call("operations/list",
            new JsonObject { ["fs"] = Fs, ["remote"] = Rel(directory) }, cancellation);
        var result = new List<DriveEntry>();
        foreach (var node in json["list"] as JsonArray ?? new JsonArray())
            if (node is JsonObject item)
                result.Add(Entry(item));
        return result;
    }

    public DriveEntry? Stat(string path, CancellationToken cancellation)
    {
        var rel = Rel(path);
        var json = _host.Call("operations/stat",
            new JsonObject { ["fs"] = Fs, ["remote"] = rel }, cancellation);
        if (json["item"] is not JsonObject item)
            return null;
        var entry = Entry(item);
        return rel.Length == 0 ? entry with { Name = Name } : entry;
    }

    public void CreateDirectory(string path, CancellationToken cancellation) =>
        _host.Call("operations/mkdir", new JsonObject { ["fs"] = Fs, ["remote"] = Rel(path) }, cancellation);

    public void Delete(string path, CancellationToken cancellation)
    {
        var entry = Stat(path, cancellation) ?? throw new DriveException("Not found");
        _host.Call(entry.IsDirectory ? "operations/purge" : "operations/deletefile",
            new JsonObject { ["fs"] = Fs, ["remote"] = Rel(path) }, cancellation);
    }

    public void Rename(string from, string to, CancellationToken cancellation)
    {
        var entry = Stat(from, cancellation) ?? throw new DriveException("Not found");
        if (entry.IsDirectory)
            _host.Call("sync/move", new JsonObject
            {
                ["srcFs"] = Fs + Rel(from),
                ["dstFs"] = Fs + Rel(to),
                ["deleteEmptySrcDirs"] = true,
            }, cancellation);
        else
            _host.Call("operations/movefile", new JsonObject
            {
                ["srcFs"] = Fs, ["srcRemote"] = Rel(from),
                ["dstFs"] = Fs, ["dstRemote"] = Rel(to),
            }, cancellation);
    }

    public void CopyFile(string from, string to, CancellationToken cancellation) =>
        _host.RunJob("operations/copyfile", new JsonObject
        {
            ["srcFs"] = Fs, ["srcRemote"] = Rel(from),
            ["dstFs"] = Fs, ["dstRemote"] = Rel(to),
        }, null, cancellation);

    public byte[] Read(string path, IProgress<long>? progress, CancellationToken cancellation)
    {
        using var stream = _host.Open(Fs, Rel(path), cancellation);
        using var buffer = new MemoryStream();
        var chunk = new byte[64 * 1024];
        int read;
        while ((read = stream.Read(chunk, 0, chunk.Length)) > 0)
        {
            cancellation.ThrowIfCancellationRequested();
            buffer.Write(chunk, 0, read);
            progress?.Report(buffer.Length);
        }
        return buffer.ToArray();
    }

    /// <summary>Upload under a temporary name, then move over the
    /// target, so a reader never sees a half-written file.</summary>
    public void Write(string path, byte[] bytes, CancellationToken cancellation)
    {
        var staging = Path.Combine(Path.GetTempPath(), "lightspeed-" + Guid.NewGuid().ToString("N"));
        try
        {
            File.WriteAllBytes(staging, bytes);
            Upload(staging, path, null, cancellation);
        }
        finally
        {
            if (File.Exists(staging))
                File.Delete(staging);
        }
    }

    public void Download(string path, string localPath, IProgress<long>? progress,
        CancellationToken cancellation) =>
        _host.RunJob("operations/copyfile", new JsonObject
        {
            ["srcFs"] = Fs, ["srcRemote"] = Rel(path),
            ["dstFs"] = Path.GetDirectoryName(localPath) ?? ".",
            ["dstRemote"] = Path.GetFileName(localPath),
        }, progress, cancellation);

    public void Upload(string localPath, string path, IProgress<long>? progress,
        CancellationToken cancellation)
    {
        var rel = Rel(path);
        var cut = rel.LastIndexOf('/');
        var directory = cut < 0 ? "" : rel[..cut];
        var name = cut < 0 ? rel : rel[(cut + 1)..];
        var temporary = name + ".lspart";
        _host.RunJob("operations/copyfile", new JsonObject
        {
            ["srcFs"] = Path.GetDirectoryName(localPath) ?? ".",
            ["srcRemote"] = Path.GetFileName(localPath),
            ["dstFs"] = Fs,
            ["dstRemote"] = directory.Length == 0 ? temporary : directory + "/" + temporary,
        }, progress, cancellation);
        _host.Call("operations/movefile", new JsonObject
        {
            ["srcFs"] = Fs, ["srcRemote"] = directory.Length == 0 ? temporary : directory + "/" + temporary,
            ["dstFs"] = Fs, ["dstRemote"] = rel,
        }, cancellation);
    }
}
