using System.Text;
using System.Xml.Linq;

using SteamKit2;
using SteamKit2.Authentication;
using SteamKit2.Internal;

return await Run(args);

static async Task<int> Run(string[] args)
{
    try
    {
        if (args.Length == 2 && args[0] == "auth")
        {
            if (!Path.IsPathFullyQualified(args[1]) || File.Exists(args[1]))
                throw new PublisherException("Use a new absolute token-file path outside the repository.");
            Console.Write("Steam account: ");
            var account = Console.ReadLine() ?? "";
            Console.Write("Password: ");
            var password = new StringBuilder();
            while (true)
            {
                var key = Console.ReadKey(true);
                if (key.Key == ConsoleKey.Enter) break;
                if (key.Key == ConsoleKey.Backspace) { if (password.Length > 0) password.Length--; }
                else if (!char.IsControl(key.KeyChar)) password.Append(key.KeyChar);
            }
            Console.WriteLine();
            using var session = new Session();
            await session.Connect();
            var auth = await session.Client.Authentication.BeginAuthSessionViaCredentialsAsync(new AuthSessionDetails
            {
                Username = account, Password = password.ToString(), IsPersistentSession = true,
                Authenticator = new UserConsoleAuthenticator()
            });
            password.Clear();
            var result = await auth.PollingWaitForResultAsync();
            await File.WriteAllTextAsync(args[1], result.RefreshToken, new UTF8Encoding(false));
            Console.WriteLine("Saved refresh token. Upload it as STEAM_REFRESH_TOKEN, then remove the local file.");
            return 0;
        }
        if (args.Length != 2 || args[0] is not ("check" or "publish" or "validate"))
            throw new PublisherException("Usage: check|publish|validate <package>, or auth <new-token-file>.");
        var workshopId = Environment.GetEnvironmentVariable("WORKSHOP_ID");
        if (!ulong.TryParse(workshopId, out var id) || id == 0)
        {
            if (args[0] != "validate" && (args[0] != "check" || !string.IsNullOrEmpty(workshopId)))
                throw new PublisherException("Missing Workshop ID.");
            id = 1;
        }
        var about = XDocument.Load(Path.Combine(args[1], "VehiclePhysics", "About", "About.xml"));
        var versions = about.Root?.Element("supportedVersions")?.Elements("li").Select(e => e.Value.Trim()).ToArray();
        if (versions == null || versions.Length == 0 || versions.Any(string.IsNullOrEmpty))
            throw new PublisherException("Missing supported RimWorld versions.");
        string[] tags = ["Mod", .. versions];
        var descriptions = new List<Description>();
        foreach (var (code, language) in new[] { ("en", 0), ("zh-CN", 6), ("zh-TW", 7) })
        {
            var text = File.ReadAllText(Path.Combine(args[1], "Workshop", code + ".bbcode")).Trim();
            if (text.Length == 0 || Encoding.UTF8.GetByteCount(text) >= 8000)
                throw new PublisherException("Invalid Workshop description.");
            descriptions.Add(new(language, text, tags));
        }
        if (args[0] == "validate")
        {
            // Round-trip the actual protobuf requests used for each language without a Steam connection.
            foreach (var item in descriptions)
            {
                var request = CreateUpdate(id, item, null);
                using var stream = new MemoryStream();
                ProtoBuf.Serializer.Serialize(stream, request);
                stream.Position = 0;
                var copy = ProtoBuf.Serializer.Deserialize<CPublishedFile_Update_Request>(stream);
                if (copy.language != item.Language || copy.file_description != item.Text || copy.publishedfileid != id ||
                    !copy.tags.SequenceEqual(tags))
                    throw new PublisherException("Localized request serialization failed.");
            }

            Console.WriteLine("PASS: localized descriptions and update requests (no login).");
            return 0;
        }
        var username = Secret("STEAM_USERNAME");
        var refreshToken = Secret("STEAM_REFRESH_TOKEN");
        using var live = new Session();
        await live.Connect();
        await live.Login(username, refreshToken);
        if (live.Client.SteamID?.ConvertToUInt64() != 76561198282827726UL)
            throw new PublisherException("Unexpected Workshop account.");
        if (args[0] == "check" && string.IsNullOrEmpty(workshopId))
        {
            Console.WriteLine("Verified Steam account before item creation.");
            return 0;
        }
        var service = live.Client.GetHandler<SteamUnifiedMessages>()!.CreateService<PublishedFile>();
        // Read all languages and verify ownership before sending any description writes.
        var previous = new List<PublishedFileDetails>();
        foreach (var item in descriptions) previous.Add(await Read(id, service, item.Language, live.Client.SteamID!.ConvertToUInt64()));
        Console.WriteLine($"Workshop visibility: {previous[0].visibility} (2 = private).");
        if (args[0] == "check")
        {
            Console.WriteLine("PASS: authenticated ownership and localized read access. No descriptions changed.");
            return 0;
        }
        if (previous[0].visibility.ToString() != Secret("EXPECTED_VISIBILITY"))
            throw new PublisherException("Steam did not apply the requested visibility.");
        for (var i = 0; i < descriptions.Count; i++)
        {
            var item = descriptions[i];
            var request = CreateUpdate(id, item, previous[i]);
            bool TagsMatch(PublishedFileDetails file) => file.tags.Select(t => t.tag).ToHashSet().SetEquals(request.tags);
            if (previous[i].title != "Vehicle Physics" || Normalize(previous[i].file_description) != Normalize(item.Text) ||
                !TagsMatch(previous[i]))
            {
                var update = await service.Update(request);
                if (update.Result != EResult.OK) throw new PublisherException($"Description update rejected for language {item.Language}: {update.Result}.");
            }
            PublishedFileDetails after = previous[i];
            for (var attempt = 0; attempt < 5; attempt++)
            {
                after = await Read(id, service, item.Language, live.Client.SteamID!.ConvertToUInt64());
                if (Normalize(after.file_description) == Normalize(item.Text) && TagsMatch(after)) break;
                await Task.Delay(2000);
            }
            if (after.language != item.Language || Normalize(after.file_description) != Normalize(item.Text) ||
                after.title != "Vehicle Physics" || after.visibility != previous[i].visibility ||
                !TagsMatch(after))
                throw new PublisherException($"Post-update verification failed for language {item.Language}; inspect Workshop before retrying.");
            Console.WriteLine($"Verified Workshop tags and description: {item.Language}.");
        }
        return 0;
    }
    catch (Exception ex)
    {
        // SDK exception messages can carry authentication responses; expose only our controlled messages.
        Console.Error.WriteLine(ex is PublisherException ? ex.Message : $"Steam Workshop operation failed ({ex.GetType().Name}); verify authorization locally.");
        return 1;
    }
}

static string Secret(string key) => Environment.GetEnvironmentVariable(key) is { Length: > 0 } value
    ? value : throw new PublisherException($"Missing environment secret: {key}.");
static string Normalize(string text) => text.Replace("\r\n", "\n").TrimEnd();
static CPublishedFile_Update_Request CreateUpdate(ulong id, Description item, PublishedFileDetails? previous)
{
    var request = new CPublishedFile_Update_Request
    { appid = 294100, publishedfileid = id, language = item.Language, file_description = item.Text };
    if (previous != null)
    {
        request.title = "Vehicle Physics";
        request.visibility = previous.visibility;
    }
    // Keep community tags, but take supported game versions only from About.xml.
    var retained = previous?.tags.Select(t => t.tag).Where(tag => !Version.TryParse(tag, out _)) ?? [];
    request.tags.AddRange(retained.Concat(item.Tags).Distinct());
    return request;
}
static async Task<PublishedFileDetails> Read(ulong id, PublishedFile service, int language, ulong owner)
{
    var request = new CPublishedFile_GetDetails_Request
    { appid = 294100, language = language, includetags = true, short_description = false, strip_description_bbcode = false };
    request.publishedfileids.Add(id);
    var response = await service.GetDetails(request);
    if (response.Result != EResult.OK || response.Body.publishedfiledetails.Count != 1)
        throw new PublisherException("Cannot read the existing Workshop item.");
    var item = response.Body.publishedfiledetails[0];
    if (item.result != (uint)EResult.OK || item.publishedfileid != id || item.consumer_appid != 294100 || item.creator != owner || item.title != "Vehicle Physics")
        throw new PublisherException("Workshop identity/ownership check failed.");
    return item;
}
sealed record Description(int Language, string Text, string[] Tags);
sealed class Session : IDisposable
{
    public SteamClient Client { get; } = new();
    readonly CancellationTokenSource stop = new();
    readonly TaskCompletionSource connected = new(TaskCreationOptions.RunContinuationsAsynchronously);
    readonly TaskCompletionSource loggedIn = new(TaskCreationOptions.RunContinuationsAsynchronously);
    readonly CallbackManager manager;
    Task? pump;
    public Session()
    {
        manager = new(Client);
        manager.Subscribe<SteamClient.ConnectedCallback>(_ => connected.TrySetResult());
        manager.Subscribe<SteamClient.DisconnectedCallback>(_ =>
        {
            connected.TrySetException(new PublisherException("Steam disconnected."));
            loggedIn.TrySetException(new PublisherException("Steam disconnected."));
        });
        manager.Subscribe<SteamUser.LoggedOnCallback>(c =>
        {
            if (c.Result == EResult.OK) loggedIn.TrySetResult();
            else loggedIn.TrySetException(new PublisherException($"Steam login failed: {c.Result}. Refresh authorization locally."));
        });
    }
    public async Task Connect()
    {
        pump = Task.Run(() => { while (!stop.IsCancellationRequested) manager.RunWaitCallbacks(TimeSpan.FromMilliseconds(100)); });
        Client.Connect();
        await connected.Task.WaitAsync(TimeSpan.FromSeconds(45));
    }
    public async Task Login(string account, string token)
    {
        Client.GetHandler<SteamUser>()!.LogOn(new SteamUser.LogOnDetails
        { Username = account, AccessToken = token, ShouldRememberPassword = true });
        await loggedIn.Task.WaitAsync(TimeSpan.FromSeconds(45));
    }
    public void Dispose() { Client.Disconnect(); stop.Cancel(); pump?.Wait(TimeSpan.FromSeconds(2)); stop.Dispose(); }
}

sealed class PublisherException(string message) : Exception(message);
