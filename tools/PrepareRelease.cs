#:property TargetFramework=net10.0
#:property PublishAot=false
#:property PublishTrimmed=false

using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Text.RegularExpressions;

var root = FindRepositoryRoot();
try
{
    if (args is ["--self-test"])
    {
        ValidateVersionPolicy();
        Console.WriteLine("SmartBP version policy checks passed.");
        return;
    }

    var options = ParseOptions(args);
    var repository = options.GetValueOrDefault("repository") ?? throw new ArgumentException("--repository is required.");
    var targetCommit = options.GetValueOrDefault("target-commit") ?? throw new ArgumentException("--target-commit is required.");
    if (!Regex.IsMatch(targetCommit, "^[0-9a-fA-F]{40}$")) throw new ArgumentException("A full source commit SHA is required.");
    var token = options.GetValueOrDefault("github-token") ?? Environment.GetEnvironmentVariable("GITHUB_TOKEN") ?? "";
    if (string.IsNullOrWhiteSpace(token)) throw new InvalidOperationException("GITHUB_TOKEN is required to include Draft Releases.");

    Git(root, "cat-file", "-e", $"{targetCommit}^{{commit}}");
    using var client = new HttpClient { Timeout = TimeSpan.FromSeconds(30) };
    var history = await GetHistoryAsync(client, repository, token);
    var baseline = history.FirstOrDefault();
    var baselineCommit = baseline is null ? "" : await ActualCommitAsync(client, baseline.Release, token, repository);
    var changed = baseline is null ? [] : ChangedInputs(root, baselineCommit, targetCommit);
    var today = DateOnly.FromDateTime(DateTimeOffset.UtcNow.ToOffset(TimeSpan.FromHours(8)).DateTime);
    var moduleVersion = DecideVersion(history, changed.Count > 0, today);
    var output = new Dictionary<string, string>
    {
        ["source_sha"] = targetCommit.ToLowerInvariant(), ["module_version"] = moduleVersion,
        ["baseline_tag"] = baseline?.Tag ?? "none", ["baseline_commit"] = baselineCommit.Length == 0 ? "none" : baselineCommit,
        ["previous_version"] = baseline?.ModuleVersion ?? "none"
    };
    var outputFile = options.GetValueOrDefault("output-file") ?? Environment.GetEnvironmentVariable("GITHUB_OUTPUT");
    if (!string.IsNullOrWhiteSpace(outputFile))
        await File.AppendAllTextAsync(outputFile, string.Concat(output.Select(pair => $"{pair.Key}={pair.Value}\n")));
    Console.WriteLine(JsonSerializer.Serialize(new { source_sha = output["source_sha"], module_version = moduleVersion,
        baseline_tag = output["baseline_tag"], baseline_commit = output["baseline_commit"],
        previous_version = output["previous_version"], changed_inputs = changed }));
}
catch (Exception exception)
{
    Console.Error.WriteLine($"SmartBP release preparation blocked: {exception}");
    Environment.ExitCode = 1;
}

static string FindRepositoryRoot()
{
    foreach (var start in new[] { Environment.CurrentDirectory, AppContext.BaseDirectory })
    {
        var directory = new DirectoryInfo(start);
        while (directory is not null)
        {
            if (File.Exists(Path.Combine(directory.FullName, "neo-bpsys-wpf.slnx"))) return directory.FullName;
            directory = directory.Parent;
        }
    }
    throw new DirectoryNotFoundException("Could not locate the repository root.");
}

static Dictionary<string, string> ParseOptions(string[] arguments)
{
    var options = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
    for (var index = 0; index < arguments.Length; index++)
    {
        if (!arguments[index].StartsWith("--", StringComparison.Ordinal) || index + 1 >= arguments.Length)
            throw new ArgumentException($"Unexpected argument: {arguments[index]}");
        options[arguments[index][2..]] = arguments[++index];
    }
    return options;
}

static string Git(string root, params string[] arguments)
{
    var start = new ProcessStartInfo("git") { WorkingDirectory = root, RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
    foreach (var argument in arguments) start.ArgumentList.Add(argument);
    using var process = Process.Start(start) ?? throw new InvalidOperationException("Could not start git.");
    var stdout = process.StandardOutput.ReadToEnd();
    var stderr = process.StandardError.ReadToEnd();
    process.WaitForExit();
    if (process.ExitCode != 0) throw new InvalidOperationException($"git {string.Join(' ', arguments)} failed: {stderr.Trim()}");
    return stdout.Trim();
}

static (int Year, int Month, int Day, int Revision) ParseVersion(string value)
{
    if (!Regex.IsMatch(value, "^[0-9]{2}\\.[0-9]{1,2}\\.[0-9]{1,2}(?:\\.[0-9]+)?$")) throw new FormatException($"Invalid released ModuleVersion: '{value}'.");
    var parts = value.Split('.').Select(part => int.Parse(part, CultureInfo.InvariantCulture)).ToArray();
    _ = new DateOnly(2000 + parts[0], parts[1], parts[2]);
    if (parts.Length == 4 && parts[3] < 1) throw new FormatException($"Invalid ModuleVersion revision: '{value}'.");
    return (parts[0], parts[1], parts[2], parts.Length == 4 ? parts[3] : 0);
}

static string NextVersion(DateOnly today, IEnumerable<string> historical)
{
    var versions = historical.Select(ParseVersion).ToArray();
    if (versions.Length == 0) return $"{today.Year % 100:00}.{today.Month}.{today.Day}";
    var latest = versions.MaxBy(v => (v.Year, v.Month, v.Day, v.Revision));
    var currentDate = (today.Year % 100, today.Month, today.Day);
    var chosenDate = (latest.Year, latest.Month, latest.Day);
    if (currentDate.CompareTo(chosenDate) > 0) return $"{currentDate.Item1:00}.{currentDate.Item2}.{currentDate.Item3}";
    var revision = latest.Revision + 1;
    return $"{chosenDate.Year:00}.{chosenDate.Month}.{chosenDate.Day}.{revision}";
}

static string DecideVersion(IReadOnlyList<ReleaseRecord> history, bool changed, DateOnly today) =>
    history.Count > 0 && !changed ? history[0].ModuleVersion : NextVersion(today, history.Select(record => record.ModuleVersion));

static void ValidateVersionPolicy()
{
    var today = new DateOnly(2026, 12, 6);
    if (NextVersion(today, []) != "26.12.6" || NextVersion(today, ["26.12.6", "26.12.6.2"]) != "26.12.6.3" ||
        NextVersion(today, ["27.1.3"]) != "27.1.3.1" ||
        DecideVersion([new("draft", "26.12.6.2", default)], false, today) != "26.12.6.2" || ParseVersion("26.12.6.1") != (26, 12, 6, 1))
        throw new InvalidOperationException("SmartBP version policy validation failed.");
}

static async Task<JsonDocument> GetJsonAsync(HttpClient client, string url, string token, bool asset = false)
{
    using var request = new HttpRequestMessage(HttpMethod.Get, url);
    request.Headers.UserAgent.ParseAdd("neo-bpsys-wpf-smartbp-release-automation");
    request.Headers.Add("X-GitHub-Api-Version", "2022-11-28");
    request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue(asset ? "application/octet-stream" : "application/vnd.github+json"));
    if (token.Length > 0) request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
    using var response = await client.SendAsync(request);
    response.EnsureSuccessStatusCode();
    return JsonDocument.Parse(await response.Content.ReadAsStreamAsync());
}

static async Task<List<ReleaseRecord>> GetHistoryAsync(HttpClient client, string repository, string token)
{
    var releases = new List<JsonElement>();
    for (var page = 1; ; page++)
    {
        using var document = await GetJsonAsync(client, $"https://api.github.com/repos/{repository}/releases?per_page=100&page={page}", token);
        var values = document.RootElement.EnumerateArray().ToArray();
        releases.AddRange(values.Select(value => value.Clone()));
        if (values.Length < 100) break;
    }
    var history = new List<ReleaseRecord>();
    foreach (var release in releases.OrderByDescending(item => item.GetProperty("id").GetInt64()))
    {
        var assets = release.GetProperty("assets").EnumerateArray().ToArray();
        var hasArchive = assets.Any(item => item.GetProperty("name").GetString() == "SmartBpModule.7z");
        var manifestAsset = assets.FirstOrDefault(item => item.GetProperty("name").GetString() == "SmartBpModuleManifest.json");
        if (!hasArchive || manifestAsset.ValueKind == JsonValueKind.Undefined) continue;
        using var manifest = await GetJsonAsync(client, manifestAsset.GetProperty("url").GetString()!, token, asset: true);
        if (manifest.RootElement.GetProperty("ComponentId").GetString() != "SmartBpModule")
            throw new InvalidDataException($"Invalid SmartBP manifest in Release '{release.GetProperty("tag_name").GetString()}'.");
        var version = manifest.RootElement.GetProperty("ModuleVersion").GetString()!;
        _ = ParseVersion(version);
        history.Add(new(release.GetProperty("tag_name").GetString()!, version, release.Clone()));
    }
    return history;
}

static async Task<string> ActualCommitAsync(HttpClient client, JsonElement release, string token, string repository)
{
    var tag = release.GetProperty("tag_name").GetString()!;
    var url = $"https://api.github.com/repos/{repository}/git/ref/tags/{Uri.EscapeDataString(tag)}";
    for (var attempt = 0; attempt < 8; attempt++)
    {
        JsonDocument reference;
        try { reference = await GetJsonAsync(client, url, token); }
        catch (HttpRequestException exception) when (attempt == 0 && exception.StatusCode == HttpStatusCode.NotFound && release.GetProperty("draft").GetBoolean() &&
            Regex.IsMatch(release.GetProperty("target_commitish").GetString() ?? "", "^[0-9a-fA-F]{40}$"))
        { return release.GetProperty("target_commitish").GetString()!.ToLowerInvariant(); }
        using (reference)
        {
            var obj = reference.RootElement.GetProperty("object");
            var sha = obj.GetProperty("sha").GetString()!;
            if (!Regex.IsMatch(sha, "^[0-9a-fA-F]{40}$")) break;
            if (obj.GetProperty("type").GetString() == "commit") return sha.ToLowerInvariant();
            if (obj.GetProperty("type").GetString() != "tag") break;
            url = $"https://api.github.com/repos/{repository}/git/tags/{sha}";
        }
    }
    throw new InvalidOperationException($"Cannot resolve actual tag commit for Release '{tag}'.");
}

static List<string> ChangedInputs(string root, string baseline, string target)
{
    var paths = new[] {
        "neo-bpsys-wpf.SmartBp.Module/", "neo-bpsys-wpf.ProductTour/",
        "neo-bpsys-wpf.Core/AppConstants.cs", "neo-bpsys-wpf.Core/IAppHost.cs",
        "neo-bpsys-wpf.Core/Abstractions/ViewModelBase.cs", "neo-bpsys-wpf.Core/Abstractions/ObservableObjectBase.cs",
        "neo-bpsys-wpf.Core/Abstractions/Services/ISmartBp*.cs", "neo-bpsys-wpf.Core/Abstractions/Services/IPaddle*.cs",
        "neo-bpsys-wpf.Core/Abstractions/Services/IOcr*.cs", ":(glob)neo-bpsys-wpf.Core/Models/*.cs",
        "neo-bpsys-wpf.Core/Models/SmartBpModule/", "neo-bpsys-wpf.Core/Models/ScoreSystem/",
        "neo-bpsys-wpf.Core/Enums/BanListName.cs", "neo-bpsys-wpf.Core/Enums/Camp.cs",
        "neo-bpsys-wpf.Core/Enums/CaptureMethod.cs", "neo-bpsys-wpf.Core/Enums/GameAction.cs",
        "neo-bpsys-wpf.Core/Enums/GameProgress.cs", "neo-bpsys-wpf.Core/Enums/GameResult.cs",
        "neo-bpsys-wpf.Core/Enums/Map.cs", "neo-bpsys-wpf.Core/Enums/TeamType.cs", "neo-bpsys-wpf.Core/Enums/TraitType.cs",
        "neo-bpsys-wpf.Core/Events/GameGuidance*.cs", "neo-bpsys-wpf.Core/Events/Character*.cs",
        "neo-bpsys-wpf.Core/Helpers/MessageBoxHelper.cs", "neo-bpsys-wpf.Core/neo-bpsys-wpf.Core.csproj",
        "Directory.Build.props", "Directory.Build.targets", "Directory.Packages.props", "SmartBpModuleAssemblyOwnership.json",
        "neo-bpsys-wpf/Resources/SmartBpManagedAssets.json", "build.ps1", ":(exclude,glob)**/*.md"
    };
    return Git(root, ["diff", "--name-only", "--no-renames", baseline, target, "--", .. paths]).Split('\n', StringSplitOptions.RemoveEmptyEntries).ToList();
}

sealed record ReleaseRecord(string Tag, string ModuleVersion, JsonElement Release);
