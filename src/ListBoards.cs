// Microsoft Whiteboard Playwright Bulk Exporter
//
// How it works:
//   1. Opens Edge with your existing profile (already authenticated)
//   2. Navigates to whiteboard.cloud.microsoft to trigger auth
//   3. Captures the Bearer token from the first API request
//   4. Uses that token to directly call the REST API for all boards:
//      GET https://us.whiteboard.microsoft.com/api/v1.0/whiteboards
//      GET https://us.whiteboard.microsoft.com/api/v1.0/whiteboards/{id}
//      GET https://us.whiteboard.microsoft.com/api/v1.0/whiteboards/{id}/sync (blob URL)
//   5. Saves full JSON vector data + screenshots for every board
//
// Prerequisites:
//   - Microsoft Edge installed (signed into your Microsoft account)
//   - Close Edge before running (can't share a profile with a running browser)
//
// Usage:
//   dotnet run ListBoards.cs                     (list + export all boards' raw data)
//   dotnet run ListBoards.cs -- --list-only      (just show the board list)
//   dotnet run ListBoards.cs -- --id <guid>      (single board)
//   dotnet run ListBoards.cs -- --out <dir>      (custom output folder; default ./output)
//   dotnet run ListBoards.cs -- --install        (download the Playwright browser, once)

#:package Microsoft.Playwright@1.49.0

using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization.Metadata;
using Microsoft.Playwright;

// ── Install browsers if requested (run this once before first use) ─────────
// Usage: dotnet run ListBoards.cs -- --install
if (args.Contains("--install"))
{
    Console.WriteLine("Installing Playwright browsers...");
    int rc = Microsoft.Playwright.Program.Main(["install", "chromium", "--with-deps"]);
    Console.WriteLine(rc == 0 ? "Done. You can now run: dotnet run ListBoards.cs -- --list-only" : $"Install exited with code {rc}");
    return rc;
}

// ── Configuration ──────────────────────────────────────────────────────────

const string BaseUrl   = "https://whiteboard.cloud.microsoft";

bool listOnly      = args.Contains("--list-only");
bool skipExisting  = !args.Contains("--redo");  // default: skip boards already exported
string? singleId   = args.Contains("--id") ? args[Array.IndexOf(args, "--id") + 1] : null;
// Output root (override with --out <dir>). Defaults to ./output under the current directory.
string OutputDir   = args.Contains("--out") ? args[Array.IndexOf(args, "--out") + 1]
                                            : Path.Combine(Directory.GetCurrentDirectory(), "output");

var jOpts = new JsonSerializerOptions
{
    WriteIndented = true,
    TypeInfoResolver = new DefaultJsonTypeInfoResolver()
};

Directory.CreateDirectory(Path.Combine(OutputDir, "boards"));

Console.WriteLine("Microsoft Whiteboard Bulk Exporter");
Console.WriteLine("==================================");
Console.WriteLine($"Output: {OutputDir}");
Console.WriteLine();

// ── Launch browser ─────────────────────────────────────────────────────────
// We use a PERSISTENT temp profile so the user only needs to sign in once.
// On first run: a browser window opens, sign in with your Microsoft account.
// On subsequent runs: the session is reused automatically.

using var playwright = await Playwright.CreateAsync();

// Persistent profile lives in temp — preserves login across runs
var persistentProfileDir = Path.Combine(Path.GetTempPath(), "wb-exporter-profile");
Directory.CreateDirectory(persistentProfileDir);
Console.WriteLine($"Browser profile: {persistentProfileDir}");
Console.WriteLine("(Sign in on first run; subsequent runs reuse the session)");
Console.WriteLine();

IBrowserContext context;
try
{
    // Try system msedge first (no download needed); fall back to Playwright bundled Chromium
    context = await playwright.Chromium.LaunchPersistentContextAsync(
        persistentProfileDir,
        new BrowserTypeLaunchPersistentContextOptions
        {
            Channel  = "msedge",
            Headless = false,
            SlowMo   = 100,
            Args     = ["--disable-blink-features=AutomationControlled"],
            ViewportSize = new ViewportSize { Width = 1440, Height = 900 },
        });
    Console.WriteLine("Launched: msedge (system install)");
}
catch
{
    // Fall back to Playwright's bundled Chromium (needs: dotnet run WhiteboardExport.cs -- --install)
    context = await playwright.Chromium.LaunchPersistentContextAsync(
        persistentProfileDir,
        new BrowserTypeLaunchPersistentContextOptions
        {
            Headless = false,
            SlowMo   = 100,
            Args     = ["--disable-blink-features=AutomationControlled"],
            ViewportSize = new ViewportSize { Width = 1440, Height = 900 },
        });
    Console.WriteLine("Launched: Playwright Chromium");
}

// ── Phase 1: Navigate to board picker and capture ALL auth tokens ──────────

Console.WriteLine();
Console.WriteLine("Phase 1: Capturing auth tokens + board list from picker...");

// Collect ALL unique bearer tokens seen (work account + personal/MSA account)
var bearerTokens = new List<string>();
string? bearerToken = null;
string? apiBase = null;
string? userId  = null;

// Also capture complete board-list responses directly from the network
var boardListResponses = new List<string>();
bool phase1Active = true;  // only log board-list captures during Phase 1

context.Request += (_, req) =>
{
    if (!req.Url.Contains("whiteboard")) return;
    var auth = req.Headers.GetValueOrDefault("authorization", "");
    if (!auth.StartsWith("Bearer ")) return;
    var tok = auth["Bearer ".Length..];
    if (!bearerTokens.Contains(tok))
    {
        bearerTokens.Add(tok);
        bearerToken ??= tok;
        Console.WriteLine($"  Captured bearer token #{bearerTokens.Count} ({tok.Length} chars)");
    }
};

context.Response += async (_, resp) =>
{
    try
    {
        if (!resp.Ok) return;
        if (!resp.Url.Contains("whiteboard")) return;
        var ct = resp.Headers.GetValueOrDefault("content-type", "");
        if (!ct.Contains("json")) return;
        var body = await resp.TextAsync();
        // Board list responses are large JSON arrays containing "baseApi" + "id" fields
        if (body.Length > 500 && body.Contains("\"baseApi\"") && body.Contains("\"ownerTenantId\""))
        {
            boardListResponses.Add(body);
            if (phase1Active)
                Console.WriteLine($"  Captured board list response from: {resp.Url} ({body.Length / 1024}KB)");
        }
    }
    catch { }
};

var page = await context.NewPageAsync();

// Wait for auth tokens — also wait longer so the board picker fully loads
Console.Write("  Opening whiteboard.cloud.microsoft (waiting for board picker to load) ... ");
try
{
    await page.GotoAsync(BaseUrl, new PageGotoOptions { Timeout = 40_000, WaitUntil = WaitUntilState.NetworkIdle });
}
catch { /* timeout is ok — we just need the tokens + responses */ }

// Extra wait to let lazy-loaded board responses come in, then also click
// "All my whiteboards" to trigger the API call for the full personal board list
await Task.Delay(3000);
Console.Write("  Clicking 'All my whiteboards' to load full personal board list ... ");
try
{
    // Try several selector patterns the link might use
    var selectors = new[]
    {
        "text=All my whiteboards",
        "text=See all",
        "text=View all",
        "[aria-label*='all' i]",
        "a[href*='all']",
    };
    foreach (var sel in selectors)
    {
        var el = page.Locator(sel).First;
        if (await el.CountAsync() > 0)
        {
            await el.ClickAsync(new LocatorClickOptions { Timeout = 5000 });
            Console.Write($"clicked ({sel}) ... ");
            await Task.Delay(3000); // wait for API response
            break;
        }
    }
    Console.WriteLine("done");
}
catch { Console.WriteLine("(link not found — using cached board list)"); }

await Task.Delay(2000); // final wait for any trailing responses

// Wait up to 15 seconds for at least one bearer token to appear
for (int i = 0; i < 30 && bearerTokens.Count == 0; i++)
    await Task.Delay(500);

if (bearerTokens.Count == 0)
{
    Console.WriteLine();
    Console.WriteLine("  No bearer token captured automatically.");
    Console.WriteLine("  Please sign in to Whiteboard in the browser window that opened,");
    Console.WriteLine("  then press Enter here to continue...");
    Console.ReadLine();

    for (int i = 0; i < 20 && bearerTokens.Count == 0; i++)
        await Task.Delay(500);
}

if (bearerTokens.Count == 0)
{
    Console.Error.WriteLine("ERROR: Could not capture auth token. Exiting.");
    await context.CloseAsync();
    return 1;
}

Console.WriteLine($"  {bearerTokens.Count} auth token(s) captured. {boardListResponses.Count} board list response(s) intercepted.");
phase1Active = false;

// ── Phase 2: Get full board list ───────────────────────────────────────────

var boards = new List<BoardInfo>();
Console.WriteLine();
Console.WriteLine("Phase 2: Fetching complete board list...");

// Start with any board lists intercepted directly from the browser
foreach (var captured in boardListResponses)
{
    var parsed = ParseBoardList(captured);
    if (parsed.Count > 0)
    {
        Console.WriteLine($"  Parsed {parsed.Count} boards from intercepted response");
        boards.AddRange(parsed);
    }
}

// Also try the REST API with each captured token
apiBase ??= "us.whiteboard.microsoft.com";

var listEndpoints = new[]
{
    $"https://{apiBase}/api/v1.0/whiteboards",
    $"https://{apiBase}/api/v1/whiteboards",
    $"https://whiteboard.microsoft.com/api/v1.0/whiteboards",
    $"https://whiteboard.microsoft.com/api/v1/whiteboards",
};

// Snapshot the list: the context.Request handler may still add tokens on
// background requests while we're awaiting inside this loop, which would
// otherwise throw "Collection was modified" mid-enumeration.
foreach (var tok in bearerTokens.ToList())
{
    using var http2 = new HttpClient();
    http2.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", tok);
    http2.DefaultRequestHeaders.Add("User-Agent", "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36");
    http2.DefaultRequestHeaders.Add("Accept", "application/json");
    http2.DefaultRequestHeaders.Add("Origin", "https://whiteboard.cloud.microsoft");
    http2.DefaultRequestHeaders.Add("Referer", "https://whiteboard.cloud.microsoft/");

    foreach (var endpoint in listEndpoints)
    {
        try
        {
            var resp = await http2.GetAsync(endpoint);
            if (!resp.IsSuccessStatusCode) continue;
            var body = await resp.Content.ReadAsStringAsync();
            var parsed = ParseBoardList(body);
            if (parsed.Count > 0)
            {
                Console.WriteLine($"  API {endpoint}: {parsed.Count} boards (token #{bearerTokens.IndexOf(tok) + 1})");
                File.WriteAllText(Path.Combine(OutputDir, $"boards-list-token{bearerTokens.IndexOf(tok) + 1}.json"), body);
                boards.AddRange(parsed);
                break;
            }
        }
        catch { }
    }
}

// Deduplicate by board ID
boards = boards.GroupBy(b => b.Id).Select(g => g.First()).Where(b => !string.IsNullOrEmpty(b.Id)).ToList();

// ── Also load boards from the Whiteboard app's HTTP cache (personal account) ─
// If the Whiteboard Windows app is installed, it stores the personal-account board list
// in its Chromium disk cache. Scanning it picks up consumer boards the REST API may not
// return. The exact cache filenames vary per machine, so we scan the whole Cache_Data
// folder rather than a fixed file. This is entirely optional and skipped if absent.
var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
var wbCacheDir = Path.Combine(localAppData,
    "Packages", "Microsoft.Whiteboard_8wekyb3d8bbwe", "LocalState", "EBWebView", "Default", "Cache", "Cache_Data");
if (Directory.Exists(wbCacheDir))
{
    foreach (var cacheFile in Directory.EnumerateFiles(wbCacheDir, "f_*"))
    {
        try
        {
            var cacheBytes = File.ReadAllBytes(cacheFile);
            if (cacheBytes.Length < 500) continue;
            // The cache entry is: [binary chrome header] [HTTP response header] [JSON body]
            var cacheText = System.Text.Encoding.Latin1.GetString(cacheBytes);
            int jsonStart = cacheText.IndexOf('[');
            if (jsonStart < 0) continue;
            var json = cacheText[jsonStart..];
            int jsonEnd = json.LastIndexOf(']');
            if (jsonEnd < 0) continue;
            json = json[..(jsonEnd + 1)];
            if (!json.Contains("\"id\"")) continue;   // only board-list-shaped entries
            var cached = ParseBoardList(json);
            if (cached.Count > 0)
            {
                Console.WriteLine($"  Whiteboard app cache: {cached.Count} personal-account boards found");
                boards.AddRange(cached);
                File.WriteAllText(Path.Combine(OutputDir, "boards-list-personal.json"), json);
                break;   // found the board-list entry; stop scanning
            }
        }
        catch { /* skip unreadable/binary cache entries */ }
    }
}

// Final deduplication
boards = boards.GroupBy(b => b.Id).Select(g => g.First()).Where(b => !string.IsNullOrEmpty(b.Id)).ToList();

// Note: tokens captured during board picker load work for both work and personal boards
// (the sync endpoint uses board-level auth, not account-type auth)

// If API didn't work, fall back to board IDs from local thumbnail cache
if (boards.Count == 0)
{
    Console.WriteLine("  API board list unavailable — using locally cached board IDs from thumbnails");
    boards = Directory.GetFiles(Path.Combine(OutputDir, "thumbnails"), "*.png")
        .Select(f => new BoardInfo
        {
            Id      = Path.GetFileNameWithoutExtension(f).Replace("thumbnail_", ""),
            BaseApi = apiBase ?? "us.whiteboard.microsoft.com"
        })
        .ToList();
}

if (singleId != null)
    boards = boards.Where(b => b.Id == singleId).ToList();

Console.WriteLine($"  Boards to export: {boards.Count}");

if (listOnly)
{
    Console.WriteLine();
    boards.Take(20).ToList().ForEach(b => Console.WriteLine($"  {b.Id}  {b.Title ?? "(untitled)"}  [{b.CreatedTime:d}]"));
    if (boards.Count > 20) Console.WriteLine($"  ... and {boards.Count - 20} more");
    await context.CloseAsync();
    return 0;
}

// ── Phase 3: Export each board ─────────────────────────────────────────────

Console.WriteLine();
Console.WriteLine("Phase 3: Exporting boards...");

using var http = new HttpClient();
http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", bearerTokens[0]);
http.DefaultRequestHeaders.Add("User-Agent", "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36");
http.DefaultRequestHeaders.Add("Accept", "application/json");
http.DefaultRequestHeaders.Add("Origin", "https://whiteboard.cloud.microsoft");
http.DefaultRequestHeaders.Add("Referer", "https://whiteboard.cloud.microsoft/");

// Single reusable board page — avoids resource exhaustion from per-board page creation
var boardPage = await context.NewPageAsync();
string currentBoardId = "";
var boardResponses = new System.Collections.Concurrent.ConcurrentBag<string>();

boardPage.Response += async (_, r) =>
{
    if (!r.Ok || string.IsNullOrEmpty(currentBoardId)) return;
    var u = r.Url;
    if (!u.Contains("whiteboard")) return;
    // Only capture URLs that reference the specific board being exported
    if (!u.Contains(currentBoardId)) return;
    var ct = r.Headers.GetValueOrDefault("content-type", "");
    if (!ct.Contains("json")) return;
    try
    {
        var body = await r.TextAsync();
        if (body.Length > 50)
            boardResponses.Add($"// {u}\n{body}");
    }
    catch { }
};

int exported = 0, failed = 0;

foreach (var board in boards)
{
    var boardDir = Path.Combine(OutputDir, "boards", board.Id);
    Directory.CreateDirectory(boardDir);

    Console.Write($"  [{exported + failed + 1}/{boards.Count}] {board.Id} ... ");

    // Skip if already exported (has a sync blob or JSON content file)
    if (skipExisting)
    {
        var boardDir2 = Path.Combine(OutputDir, "boards", board.Id);
        bool hasContent = Directory.Exists(boardDir2) &&
            (Directory.GetFiles(boardDir2, "*.bin").Length > 0 ||
             Directory.GetFiles(boardDir2, "content.json").Length > 0);
        if (hasContent)
        {
            Console.WriteLine("skipped (already exported)");
            exported++;
            continue;
        }
    }

    bool success = false;

    // ── 3a. Try REST API for board metadata + sync URL ──────────────────────
    string? syncBlobUrl = null;
    try
    {
        var metaUrl = $"https://{board.BaseApi}/api/v1.0/whiteboards/{board.Id}";
        var metaResp = await http.GetAsync(metaUrl);
        if (metaResp.IsSuccessStatusCode)
        {
            var meta = await metaResp.Content.ReadAsStringAsync();
            File.WriteAllText(Path.Combine(boardDir, "metadata.json"), FormatJson(meta));
            
            // Look for a sync/blob URL in the metadata
            if (JsonNode.Parse(meta) is JsonObject mObj)
            {
                syncBlobUrl = mObj["syncBlobUrl"]?.ToString()
                    ?? mObj["blobUrl"]?.ToString()
                    ?? mObj["contentUrl"]?.ToString();
            }
            Console.Write("meta✓ ");
            success = true;
        }
    }
    catch { }

    // ── 3b. Try board sync/content endpoints ───────────────────────────────
    var contentEndpoints = new List<string>
    {
        $"https://{board.BaseApi}/api/v1.0/whiteboards/{board.Id}/sync",
        $"https://{board.BaseApi}/api/v1.0/whiteboards/{board.Id}/elements",
        $"https://{board.BaseApi}/api/v1.0/whiteboards/{board.Id}/content",
        $"https://{board.BaseApi}/api/v1/whiteboards/{board.Id}",
    };

    if (syncBlobUrl != null)
        contentEndpoints.Insert(0, syncBlobUrl);

    foreach (var url in contentEndpoints)
    {
        try
        {
            var resp = await http.GetAsync(url);
            if (!resp.IsSuccessStatusCode) continue;
            var contentType = resp.Content.Headers.ContentType?.MediaType ?? "";
            var body = await resp.Content.ReadAsByteArrayAsync();

            if (body.Length < 10) continue;

            if (contentType.Contains("json"))
            {
                var json = Encoding.UTF8.GetString(body);
                File.WriteAllText(Path.Combine(boardDir, "content.json"), FormatJson(json));
                Console.Write("content✓ ");
                success = true;
                break;
            }
            else
            {
                // Binary sync data (e.g. Fluid Framework blob)
                var ext = url.Contains("sync") ? "syncblob" : "bin";
                File.WriteAllBytes(Path.Combine(boardDir, $"content.{ext}"), body);
                Console.Write($"blob({body.Length / 1024}KB)✓ ");
                success = true;
                break;
            }
        }
        catch { }
    }

    // ── 3c. Navigate shared page for screenshot + board-specific API capture ──
    try
    {
        // Reset for this board
        currentBoardId = board.Id;
        while (boardResponses.TryTake(out _)) { } // clear previous board's data

        var boardUrl = $"https://whiteboard.cloud.microsoft/?wbid={board.Id}";
        try
        {
            await boardPage.GotoAsync(boardUrl, new PageGotoOptions
                { Timeout = 25_000, WaitUntil = WaitUntilState.Load });
            await Task.Delay(2000);

            // Hide toolbars for cleaner screenshot
            await boardPage.EvaluateAsync(
                "() => document.querySelectorAll('[class*=toolbar],[class*=ribbon],[class*=header],[class*=nav]')" +
                ".forEach(el => el.style.display='none')");
            await boardPage.ScreenshotAsync(new PageScreenshotOptions
            {
                FullPage = false,
                Type = ScreenshotType.Png,
                Path = Path.Combine(boardDir, "screenshot.png")
            });
            Console.Write("screenshot✓ ");
            success = true;
        }
        catch { /* timeout ok — sync blob is the important artifact */ }

        // Save any board-specific API responses captured during navigation
        var captured = boardResponses.ToArray();
        currentBoardId = ""; // stop capturing for this board
        for (int i = 0; i < captured.Length; i++)
            File.WriteAllText(Path.Combine(boardDir, $"api-response-{i}.json"), captured[i]);
        if (captured.Length > 0)
        {
            Console.Write($"api({captured.Length})✓ ");
            success = true;
        }
    }
    catch (Exception ex)
    {
        Console.Write($"browser-err({ex.Message[..Math.Min(30, ex.Message.Length)]}) ");
    }

    if (success)
    {
        Console.WriteLine("✓");
        exported++;
    }
    else
    {
        Console.WriteLine("FAILED");
        failed++;
    }

    // Don't hammer the API — small delay between boards
    await Task.Delay(500);
}

await context.CloseAsync();

// ── Summary ────────────────────────────────────────────────────────────────

Console.WriteLine();
Console.WriteLine($"Export complete:");
Console.WriteLine($"  Exported : {exported}");
Console.WriteLine($"  Failed   : {failed}");
Console.WriteLine($"  Output   : {OutputDir}/boards/");

return 0;

// ── Types ──────────────────────────────────────────────────────────────────

static List<BoardInfo> ParseBoardList(string json)
{
    var result = new List<BoardInfo>();
    try
    {
        var doc = JsonNode.Parse(json);
        // Handle both array and {"value": [...]} envelope
        var arr = doc is JsonArray a ? a
            : doc?["value"] as JsonArray
            ?? doc?["boards"] as JsonArray
            ?? doc?["items"] as JsonArray;

        if (arr == null) return result;

        foreach (var item in arr)
        {
            if (item is not JsonObject obj) continue;
            result.Add(new BoardInfo
            {
                Id           = obj["id"]?.ToString() ?? "",
                Title        = obj["title"]?.ToString(),
                BaseApi      = obj["baseApi"]?.ToString() ?? "us.whiteboard.microsoft.com",
                UserId       = obj["userId"]?.ToString(),
                FolioId      = obj["folioId"]?.ToString(),
                OwnerId      = obj["ownerId"]?.ToString(),
                OwnerTenantId= obj["ownerTenantId"]?.ToString(),
                CreatedTime  = DateTime.TryParse(obj["createdTime"]?.ToString(), out var dt) ? dt : default,
                ModifiedTime = DateTime.TryParse(obj["lastModifiedTime"]?.ToString(), out var mt) ? mt : default,
            });
        }
    }
    catch { }
    return result;
}

static string FormatJson(string raw)
{
    try
    {
        using var doc = JsonDocument.Parse(raw);
        return JsonSerializer.Serialize(doc.RootElement, new JsonSerializerOptions
        {
            WriteIndented = true,
            TypeInfoResolver = new DefaultJsonTypeInfoResolver()
        });
    }
    catch { return raw; }
}

class BoardInfo
{
    public string   Id            { get; set; } = "";
    public string?  Title         { get; set; }
    public string   BaseApi       { get; set; } = "us.whiteboard.microsoft.com";
    public string?  UserId        { get; set; }
    public string?  FolioId       { get; set; }
    public string?  OwnerId       { get; set; }
    public string?  OwnerTenantId { get; set; }
    public DateTime CreatedTime   { get; set; }
    public DateTime ModifiedTime  { get; set; }
}
