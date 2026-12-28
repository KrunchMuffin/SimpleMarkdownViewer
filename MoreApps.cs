using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Platform;

namespace SimpleMarkdownViewer;

/// <summary>
/// The "More from DAB Worx" list. It comes from a public GitHub repository, so it can
/// change without a new build. Everything in it is checked here: it can only supply
/// plain text, small PNG icons and https links.
/// </summary>
internal static partial class MoreApps
{
    private const string FeedUrl = "https://raw.githubusercontent.com/KrunchMuffin/dabworx-apps/main/";
    private const string BuiltInUrl = "avares://SimpleMarkdownViewer/Assets/more-apps/";

    // Leaves this app out of its own list, and tags the links
    private const string OwnId = "simple-markdown-viewer";

    private const int MaxApps = 6;
    private const int MaxListBytes = 64 * 1024;
    private const int MaxIconBytes = 256 * 1024;

    private static readonly JsonSerializerOptions JsonOptions = new() { PropertyNameCaseInsensitive = true };

    /// <param name="Icon">A file name in the feed, then the PNG itself in base64 once loaded</param>
    public sealed record App(string Id, string Name, string Description, string Url, string Icon)
    {
        /// <summary>The app's address, tagged with the app the click came from</summary>
        public string Link => $"{Url}{(Url.Contains('?') ? '&' : '?')}utm_source={OwnId}&utm_medium=app&utm_campaign=more-apps";
    }

    public sealed record AppList(int Version, string Title, List<App> Apps);

    /// <summary>The last list downloaded, or the built-in one, without this app itself</summary>
    public static AppList Load(string cachePath)
    {
        AppList? list = null;
        try
        {
            if (File.Exists(cachePath))
                list = JsonSerializer.Deserialize<AppList>(File.ReadAllText(cachePath), JsonOptions);
            if (list?.Title == null || list.Apps == null || list.Apps.Any(a => a?.Url == null || !LinkPattern().IsMatch(a.Url)))
                list = null;
        }
        catch { /* an unreadable copy is replaced by the next download */ }

        list ??= ReadAsync((name, _) =>
        {
            using var stream = AssetLoader.Open(new Uri(BuiltInUrl + Path.GetFileName(name)));
            using var copy = new MemoryStream();
            stream.CopyTo(copy);
            return Task.FromResult(copy.ToArray());
        }).GetAwaiter().GetResult();
        return list with { Apps = list.Apps.Where(a => a.Id != OwnId).ToList() };
    }

    /// <summary>Downloads the list and its icons, and keeps them only if all of it is good</summary>
    public static async Task DownloadAsync(string cachePath, CancellationToken stop)
    {
        var feed = FeedUrl;
#if DEBUG
        // Debug builds can read the list from a test server instead
        feed = Environment.GetEnvironmentVariable("DABWORX_APPS_URL") ?? feed;
#endif
        using var http = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false });
        // HttpClient's own timeout ends once the headers arrive; this covers the whole download
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(stop);
        deadline.CancelAfter(TimeSpan.FromSeconds(30));
        var token = deadline.Token;
        http.DefaultRequestHeaders.UserAgent.ParseAdd("SimpleMarkdownViewer");

        var list = await ReadAsync(async (name, limit) =>
        {
            using var response = await http.GetAsync(feed + name, HttpCompletionOption.ResponseHeadersRead, token).ConfigureAwait(false);
            if (response.StatusCode != System.Net.HttpStatusCode.OK)
                throw new HttpRequestException($"{name}: {response.StatusCode}");
            await using var stream = await response.Content.ReadAsStreamAsync(token).ConfigureAwait(false);
            using var copy = new MemoryStream();
            var buffer = new byte[16 * 1024];
            int read;
            while ((read = await stream.ReadAsync(buffer, token).ConfigureAwait(false)) > 0)
            {
                copy.Write(buffer, 0, read);
                if (copy.Length > limit)
                    throw new InvalidDataException($"{name} is too large");
            }
            return copy.ToArray();
        }).ConfigureAwait(false);

        Directory.CreateDirectory(Path.GetDirectoryName(cachePath)!);
        var temp = cachePath + ".tmp";
        await File.WriteAllTextAsync(temp, JsonSerializer.Serialize(list), token).ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
        File.Move(temp, cachePath, overwrite: true);
    }

    private static async Task<AppList> ReadAsync(Func<string, int, Task<byte[]>> get)
    {
        var list = JsonSerializer.Deserialize<AppList>(await get("apps.json", MaxListBytes).ConfigureAwait(false), JsonOptions);
        if (list is not { Version: 1, Apps: not null } || !IsPlain(list.Title, 40) || list.Apps.Count > MaxApps)
            throw new InvalidDataException("Unsupported app list");

        var apps = new List<App>();
        foreach (var app in list.Apps)
        {
            if (app is not { Id: not null, Url: not null, Icon: not null }
                || apps.Any(other => other.Id == app.Id) || !SlugPattern().IsMatch(app.Id) || !IsPlain(app.Name, 40) || !IsPlain(app.Description, 120)
                || app.Url.Length > 200 || !LinkPattern().IsMatch(app.Url) || !IconPattern().IsMatch(app.Icon))
                throw new InvalidDataException($"Invalid entry in the app list: {app?.Id}");

            var icon = await get("icons/" + app.Icon, MaxIconBytes).ConfigureAwait(false);
            if (!IsSmallPng(icon))
                throw new InvalidDataException($"Invalid icon for {app.Id}");
            apps.Add(app with { Icon = Convert.ToBase64String(icon) });
        }
        return list with { Apps = apps };
    }

    private static bool IsPlain(string? text, int max) =>
        !string.IsNullOrWhiteSpace(text) && text.Length <= max && !text.Any(char.IsControl);

    private static bool IsSmallPng(byte[] data)
    {
        uint Number(int at) => System.Buffers.Binary.BinaryPrimitives.ReadUInt32BigEndian(data.AsSpan(at, 4));
        if (data.Length < 24 || !data.AsSpan().StartsWith(PngSignature) || !data.AsSpan(12, 4).SequenceEqual("IHDR"u8)
            || Number(16) is < 1 or > 512 || Number(20) is < 1 or > 512)
            return false;

        // Every part has to be there, through to the end marker
        var pixels = false;
        for (long at = 8; at + 12 <= data.Length;)
        {
            var kind = data.AsSpan((int)at + 4, 4);
            var next = at + 12 + Number((int)at);
            if (kind.SequenceEqual("IEND"u8))
                return pixels && next == data.Length;
            pixels |= kind.SequenceEqual("IDAT"u8);
            at = next;
        }
        return false;
    }

    private static ReadOnlySpan<byte> PngSignature => [0x89, (byte)'P', (byte)'N', (byte)'G', 0x0D, 0x0A, 0x1A, 0x0A];

    // Only characters an ordinary web address needs, so nothing is left for a shell or
    // a browser to read differently, after a complete host name
    [GeneratedRegex(@"\Ahttps://(?:[A-Za-z0-9](?:[A-Za-z0-9\-]*[A-Za-z0-9])?\.)+[A-Za-z0-9](?:[A-Za-z0-9\-]*[A-Za-z0-9])?(?:[/?][A-Za-z0-9\-._~/?=&%]*)?\z")]
    private static partial Regex LinkPattern();

    [GeneratedRegex(@"\A[a-z0-9\-]{1,40}\z")]
    private static partial Regex SlugPattern();

    [GeneratedRegex(@"\A[a-z0-9\-]{1,40}\.png\z")]
    private static partial Regex IconPattern();
}
