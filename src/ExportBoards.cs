// Microsoft Whiteboard — Per-Board Screenshot + SVG Extractor
//
// Opens each whiteboard in the browser, captures a screenshot, optionally
// generates a .whiteboard.svg from the screenshot.
//
// Usage:
//   dotnet run ExportBoards.cs                        (screenshots only, all boards)
//   dotnet run ExportBoards.cs -- --both              (screenshots AND vector .svg, all boards)
//   dotnet run ExportBoards.cs -- --id <guid>         (single board)
//   dotnet run ExportBoards.cs -- --redo              (re-generate even if already done)
//   dotnet run ExportBoards.cs -- --both --out <dir>  (write archives to a custom folder)
//
// Reads the board catalog produced by ListBoards.cs (default: ./output/boards).
// Override the catalog with --boards <dir> and the output with --out <dir>.

#:package Microsoft.Playwright@1.49.0
#:package System.Drawing.Common@9.0.0

using System.Drawing;
using System.Drawing.Imaging;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization.Metadata;
using Microsoft.Playwright;

// Source catalog: per-board folders + board list produced by ListBoards.cs.
// Override with --boards <dir>. Output archives go to --out <dir> (defaults to the catalog).
string BoardsDir = args.Contains("--boards") ? args[Array.IndexOf(args, "--boards") + 1]
                                             : Path.Combine(Directory.GetCurrentDirectory(), "output", "boards");
// Thumbnails produced by ListBoards.cs live alongside the boards catalog (../thumbnails).
string ThumbnailDir = Path.Combine(Path.GetDirectoryName(BoardsDir.TrimEnd('\\', '/')) ?? ".", "thumbnails");

bool   redo     = args.Contains("--redo");
bool   alsoSvg  = args.Contains("--both");
string? single  = args.Contains("--id") ? args[Array.IndexOf(args, "--id") + 1] : null;
// Output base folder for per-board archives. Defaults to the source catalog folder.
// The board list and titles are always read from BoardsDir (the source catalog); only
// the generated per-board archive folders are written under --out.
string outDir   = args.Contains("--out") ? args[Array.IndexOf(args, "--out") + 1] : BoardsDir;
Directory.CreateDirectory(outDir);

var boardIds = Directory.GetDirectories(BoardsDir)
    .Select(Path.GetFileName)
    .Where(id => single == null || id == single)
    .OrderBy(id => id)
    .ToList();

// If --id specified a board that has no folder yet, add it anyway
if (single != null && !boardIds.Contains(single))
    boardIds = [single];

Console.WriteLine($"Boards to open: {boardIds.Count}");
Console.WriteLine();

// ── Launch persistent browser ─────────────────────────────────────────────

using var playwright = await Playwright.CreateAsync();
var profileDir = Path.Combine(Path.GetTempPath(), "wb-exporter-profile");
Directory.CreateDirectory(profileDir);

IBrowserContext ctx;
try
{
    ctx = await playwright.Chromium.LaunchPersistentContextAsync(profileDir,
        new BrowserTypeLaunchPersistentContextOptions
        {
            Channel  = "msedge",
            Headless = false,
            // 2x device pixel ratio for high-res screenshots
            DeviceScaleFactor = 2,
            ViewportSize = new ViewportSize { Width = 1600, Height = 900 },
        });
}
catch
{
    ctx = await playwright.Chromium.LaunchPersistentContextAsync(profileDir,
        new BrowserTypeLaunchPersistentContextOptions
        {
            Headless = false,
            DeviceScaleFactor = 2,
            ViewportSize = new ViewportSize { Width = 1600, Height = 900 },
        });
}

// ── Canvas interceptor injected PER-BOARD after open (not globally) ─────
// Using AddInitScriptAsync breaks the Whiteboard app's canvas init.
// Instead we inject via EvaluateAsync after each board is detected as OPEN,
// then trigger a board redraw to capture the strokes.
const string CanvasInterceptorJs = @"(function() {
  if(window.__wbPatched) return;
  window.__wbPatched = true;
  var S = [], cur = null;
  var origGC = HTMLCanvasElement.prototype.getContext;
  HTMLCanvasElement.prototype.getContext = function(t) {
    var c = origGC.apply(this, arguments);
    if(c && t==='2d' && !c.__wbP) {
      c.__wbP = true;
      var oB=c.beginPath.bind(c), oM=c.moveTo.bind(c), oL=c.lineTo.bind(c),
          oBez=c.bezierCurveTo.bind(c), oQ=c.quadraticCurveTo.bind(c),
          oStr=c.stroke.bind(c), oFil=c.fill.bind(c);
      c.beginPath=function(){cur={d:'',sc:this.strokeStyle,fc:this.fillStyle,lw:this.lineWidth};return oB.apply(this,arguments);};
      c.moveTo=function(x,y){if(cur)cur.d+='M'+x.toFixed(2)+','+y.toFixed(2)+' ';return oM.apply(this,arguments);};
      c.lineTo=function(x,y){if(cur)cur.d+='L'+x.toFixed(2)+','+y.toFixed(2)+' ';return oL.apply(this,arguments);};
      c.bezierCurveTo=function(a,b,d,e,x,y){if(cur)cur.d+='C'+[a,b,d,e,x,y].map(function(n){return n.toFixed(2);}).join(',');return oBez.apply(this,arguments);};
      c.quadraticCurveTo=function(cx,cy,x,y){if(cur)cur.d+='Q'+[cx,cy,x,y].map(function(n){return n.toFixed(2);}).join(',');return oQ.apply(this,arguments);};
      c.stroke=function(){if(cur&&cur.d.length>3){S.push({d:cur.d.trim(),s:cur.sc,lw:cur.lw});cur=null;}return oStr.apply(this,arguments);};
      c.fill=function(){if(cur&&cur.d.length>3){S.push({d:cur.d.trim(),f:cur.fc,lw:cur.lw});cur=null;}return oFil.apply(this,arguments);};
    }
    return c;
  };
  window.__wbStrokes=S;
  window.__wbGetSvg=function(){
    if(!S.length)return null;
    var nx=1e9,ny=1e9,xx=-1e9,xy=-1e9;
    S.forEach(function(s){var m=s.d.match(/[-\d.]+/g);if(m)for(var i=0;i<m.length-1;i+=2){var x=+m[i],y=+m[i+1];if(!isNaN(x)&&!isNaN(y)){nx=Math.min(nx,x);ny=Math.min(ny,y);xx=Math.max(xx,x);xy=Math.max(xy,y);}}});
    if(xx<=nx||xy<=ny)return null;
    var p=20,vw=xx-nx+p*2,vh=xy-ny+p*2;
    var paths=S.map(function(s){if(!s.d)return '';var col=(s.s&&s.s!='rgba(0,0,0,0)')?s.s:(s.f&&s.f!='rgba(0,0,0,0)')?s.f:'#000';return '<path d=""'+s.d+'"" stroke=""'+col+'"" stroke-width=""'+(s.lw||2).toFixed(1)+'"" fill=""'+(s.f?col:'none')+'"" stroke-linecap=""round"" stroke-linejoin=""round""/>';}).filter(Boolean).join('');
    return '<svg xmlns=""http://www.w3.org/2000/svg"" viewBox=""'+(nx-p).toFixed(1)+' '+(ny-p).toFixed(1)+' '+vw.toFixed(1)+' '+vh.toFixed(1)+'""><rect x=""'+(nx-p).toFixed(1)+'"" y=""'+(ny-p).toFixed(1)+'"" width=""'+vw.toFixed(1)+'"" height=""'+vh.toFixed(1)+'"" fill=""white""/>'+paths+'</svg>';
  };
})();";

// ── Warm up: open board picker and sign in if needed ─────────────────────

Console.WriteLine("Opening board picker to establish auth session...");
var page = await ctx.NewPageAsync();

try
{
    await page.GotoAsync("https://whiteboard.cloud.microsoft",
        new PageGotoOptions { Timeout = 40_000, WaitUntil = WaitUntilState.DOMContentLoaded });
    await Task.Delay(3000);
    // If on a login/account-selection page, wait until the user finishes signing in
    if (page.Url.Contains("login.") || page.Url.Contains("microsoftonline"))
    {
        // Alert the user — the browser window needs to be in focus
        Console.Beep(880, 300); await Task.Delay(100);
        Console.Beep(1100, 300); await Task.Delay(100);
        Console.Beep(880, 500);

        // Try harder to bring window to front using Win32
        try
        {
            await page.BringToFrontAsync();
            // Also use Win32 SetForegroundWindow on all Chromium processes
            foreach (var proc in System.Diagnostics.Process.GetProcesses()
                .Where(p => p.ProcessName.Contains("chrome") || p.ProcessName.Contains("msedge") || p.ProcessName.Contains("Chromium")))
            {
                if (proc.MainWindowHandle != IntPtr.Zero)
                {
                    Win32.SetForegroundWindow(proc.MainWindowHandle);
                    Win32.ShowWindow(proc.MainWindowHandle, 9); // SW_RESTORE
                }
            }
        }
        catch { }

        Console.WriteLine();
        Console.WriteLine("  ╔══════════════════════════════════════════════════════╗");
        Console.WriteLine("  ║  *** BROWSER WINDOW OPENED — CHECK YOUR TASKBAR ***  ║");
        Console.WriteLine("  ║  Sign in with your Microsoft account to continue     ║");
        Console.WriteLine("  ║  Look for a Chromium/Chrome window in the taskbar    ║");
        Console.WriteLine("  ╚══════════════════════════════════════════════════════╝");

        // Poll for up to 10 minutes (1200 × 500ms)
        for (int i = 0; i < 1200 && (page.Url.Contains("login.") || page.Url.Contains("microsoftonline")); i++)
        {
            if (i % 20 == 0) // every 10 seconds
            {
                Console.Write($"\r  Waiting... {i/2}s — look for Chromium in taskbar  ");
                // Re-beep and re-bring-to-front every minute
                if (i > 0 && i % 120 == 0)
                {
                    Console.Beep(880, 200);
                    try { await page.BringToFrontAsync(); } catch { }
                }
            }
            await Task.Delay(500);
        }
        Console.WriteLine();
        if (page.Url.Contains("login.") || page.Url.Contains("microsoftonline"))
        {
            Console.Error.WriteLine("ERROR: Sign-in timed out after 10 minutes.");
            await ctx.CloseAsync();
            return 1;
        }
        Console.WriteLine("  Signed in! Waiting for board picker to load...");
        await Task.Delay(5000);
    }
}
catch { }

Console.WriteLine($"  Browser ready at: {page.Url}");
Console.WriteLine();

// ── Process each board ────────────────────────────────────────────────────

int ok = 0, failed = 0, skipped = 0;

foreach (var boardId in boardIds)
{
    var boardDir = Path.Combine(outDir, boardId!);
    Directory.CreateDirectory(boardDir); // ensure folder exists (new boards won't have one)

    // Skip if already done (has a board-canvas.png or board-canvas.svg)
    if (!redo &&
        (File.Exists(Path.Combine(boardDir, "board-canvas.png")) ||
         File.Exists(Path.Combine(boardDir, "board-canvas.svg"))))
    {
        Console.WriteLine($"  {boardId}  skipped");
        skipped++;
        continue;
    }

    Console.Write($"  {boardId} ... ");

    try
    {
        // Step 1: Ensure we're on the board picker
        if (!page.Url.StartsWith("https://whiteboard.cloud.microsoft") || page.Url.Contains("wbid"))
        {
            await page.GotoAsync("https://whiteboard.cloud.microsoft",
                new PageGotoOptions { Timeout = 30_000, WaitUntil = WaitUntilState.DOMContentLoaded });
            await Task.Delay(3000);
        }
        else await Task.Delay(1000);

        // DISMISS THE "GOT IT" NOTICE FIRST — it overlays the picker and blocks card clicks!
        try
        {
            var gotItBtn = page.Locator("button:has-text('Got it')").First;
            if (await gotItBtn.CountAsync() > 0)
            {
                await gotItBtn.ClickAsync(new LocatorClickOptions { Timeout = 2000 });
                Console.Write("dismissed-notice ");
                await Task.Delay(600);
            }
        }
        catch { }

        // Step 2: Board cards have no board ID in DOM attributes.
        // Strategy: sort boards by lastModifiedTime (same as picker) to get index, then click Nth card.
        Console.Write("calc-index... ");

        // Look up the board title so we can match the card by title (robust vs index math).
        string? boardTitle = GetBoardTitle(boardId, BoardsDir);

        bool clicked = false;

        // Strategy 0 (preferred): find the picker card whose title matches, scroll to it, click it.
        if (!string.IsNullOrWhiteSpace(boardTitle))
        {
            var titleEsc = boardTitle.Replace("\\", "\\\\").Replace("'", "\\'");
            var titleClick = await page.EvaluateAsync<string?>($@"() => {{
                const want = '{titleEsc}'.trim().toLowerCase();
                if (!want) return null;
                const cards = Array.from(document.querySelectorAll(
                    '[role=""gridcell""], [role=""listitem""], [class*=""card""], [class*=""board""], [class*=""item""]'
                )).filter(el => {{
                    const bb = el.getBoundingClientRect();
                    return bb.width > 20 && bb.width < window.innerWidth*0.8 && bb.height > 20 && bb.height < 600;
                }});
                for (const el of cards) {{
                    const t = ((el.getAttribute('aria-label')||'') + ' ' + (el.textContent||'')).trim().toLowerCase();
                    if (t.indexOf(want) >= 0) {{
                        el.scrollIntoView({{ behavior: 'instant', block: 'center' }});
                        return 'match';
                    }}
                }}
                return null;
            }}");
            if (titleClick == "match")
            {
                await Task.Delay(800);
                var boxJson2 = await page.EvaluateAsync<string?>($@"() => {{
                    const want = '{titleEsc}'.trim().toLowerCase();
                    const cards = Array.from(document.querySelectorAll(
                        '[role=""gridcell""], [role=""listitem""], [class*=""card""], [class*=""board""], [class*=""item""]'
                    )).filter(el => {{
                        const bb = el.getBoundingClientRect();
                        return bb.width > 20 && bb.width < window.innerWidth*0.8 && bb.height > 20 && bb.height < 600;
                    }});
                    for (const el of cards) {{
                        const t = ((el.getAttribute('aria-label')||'') + ' ' + (el.textContent||'')).trim().toLowerCase();
                        if (t.indexOf(want) >= 0) {{
                            const bb = el.getBoundingClientRect();
                            if (bb.top >= 0 && bb.top < window.innerHeight) {{
                                return JSON.stringify({{ x: bb.left + bb.width*0.3, y: bb.top + bb.height*0.3 }});
                            }}
                        }}
                    }}
                    return null;
                }}");
                if (boxJson2 != null)
                {
                    var b2 = System.Text.Json.JsonDocument.Parse(boxJson2).RootElement;
                    await page.Mouse.ClickAsync((float)b2.GetProperty("x").GetDouble(), (float)b2.GetProperty("y").GetDouble());
                    clicked = true;
                    Console.Write($"title-match('{boardTitle}') ");
                }
            }
        }

        // Load board sort order from the board list JSON files (fallback if title match failed)
        int boardIndex = clicked ? -2 : GetBoardPickerIndex(boardId, BoardsDir);
        if (!clicked) Console.Write($"idx={boardIndex} ");

        if (!clicked && boardIndex >= 0)
        {
            // The picker uses lazy dimension assignment — off-screen cards have height=0.
            // Strategy: scroll to approximate board position first, then click.
            
            // Step A: Find and scroll the card into viewport using scrollIntoView
            var cardCount = await page.EvaluateAsync<string>($@"() => {{
                const idx = {boardIndex};
                const vw = window.innerWidth, vh = window.innerHeight;
                const cards = Array.from(document.querySelectorAll(
                    '[role=""gridcell""], [role=""listitem""], [class*=""card""], [class*=""board""], [class*=""item""]'
                )).filter(el => {{
                    if (!el.offsetWidth || !el.offsetHeight) return false;
                    const bb = el.getBoundingClientRect();
                    if (!(bb.width > 20 && bb.width < vw * 0.8 && bb.height > 20 && bb.height < 600)) return false;
                    // Exclude the 'New whiteboard' create card (no board thumbnail; new/create/blank label)
                    const lbl = ((el.getAttribute('aria-label')||'') + ' ' + (el.textContent||'')).toLowerCase();
                    if (/new whiteboard|create new|blank|new board/.test(lbl)) return false;
                    return true;
                }});
                if (idx >= cards.length) return 'not-found:' + cards.length;
                cards[idx].scrollIntoView({{ behavior: 'instant', block: 'center' }});
                return 'scrolled-to-' + idx + '-of-' + cards.length;
            }}");
            Console.Write($"{cardCount} ");
            await Task.Delay(1000); // wait for scroll + render

            // Step B: Get card viewport coordinates (now it should be centered in viewport)
            var boxJson = await page.EvaluateAsync<string?>($@"() => {{
                const idx = {boardIndex};
                const vw = window.innerWidth, h = window.innerHeight;
                const cards = Array.from(document.querySelectorAll(
                    '[role=""gridcell""], [role=""listitem""], [class*=""card""], [class*=""board""], [class*=""item""]'
                )).filter(el => {{
                    if (!el.offsetWidth || !el.offsetHeight) return false;
                    const bb = el.getBoundingClientRect();
                    if (!(bb.width > 20 && bb.width < vw * 0.8 && bb.height > 20 && bb.height < 600)) return false;
                    const lbl = ((el.getAttribute('aria-label')||'') + ' ' + (el.textContent||'')).toLowerCase();
                    if (/new whiteboard|create new|blank|new board/.test(lbl)) return false;
                    return true;
                }});
                const h2 = h;
                for (const off of [0, 1, -1, 2, -2, 3, -3]) {{
                    const adj = idx + off;
                    if (adj < 0 || adj >= cards.length) continue;
                    const bb = cards[adj].getBoundingClientRect();
                    // Accept if top half of card is within viewport
                    if (bb.top >= 0 && bb.top < h2 && bb.left >= 0 && bb.width > 20 && bb.height > 20 && bb.height < 600) {{
                        return JSON.stringify({{
                            x: bb.left + bb.width * 0.3,  // click left-centre (avoid overflow menu on right)
                            y: bb.top  + bb.height * 0.3, // click upper-centre (avoid title/buttons at bottom)
                            adj, total: cards.length,
                            vpH: h2, bbTop: bb.top, bbH: bb.height
                        }});
                    }}
                }}
                return null;
            }}");

            if (boxJson != null)
            {
                var box = System.Text.Json.JsonDocument.Parse(boxJson).RootElement;
                double cx = box.GetProperty("x").GetDouble();
                double cy = box.GetProperty("y").GetDouble();
                int adj  = box.GetProperty("adj").GetInt32();
                int tot  = box.GetProperty("total").GetInt32();
                double bbTop = box.GetProperty("bbTop").GetDouble();
                double bbH   = box.GetProperty("bbH").GetDouble();
                Console.Write($"real-click at ({cx:F0},{cy:F0}) card={adj}/{tot} bbTop={bbTop:F0} bbH={bbH:F0} ");
                await page.Mouse.ClickAsync((float)cx, (float)cy);
                clicked = true;
            }
            else
            {
                Console.Write("card-not-in-viewport ");
            }
        }

        if (!clicked)
        {
            // Fallback: navigate via URL (board may not be visible or index unknown).
            // Deep-links sometimes land on the picker until the SPA processes the wbid,
            // so wait for network idle, and if we're still on the picker, reload once.
            Console.Write("direct-nav-fallback... ");
            try
            {
                await page.GotoAsync($"https://whiteboard.cloud.microsoft/?wbid={boardId}",
                    new PageGotoOptions { Timeout = 45_000, WaitUntil = WaitUntilState.NetworkIdle });
            }
            catch { }
            await Task.Delay(3000);
            // If the picker is still showing (many SVGs, no big canvas), force a reload of the deep-link.
            try
            {
                var stillPicker = await page.EvaluateAsync<bool>(@"() => {
                    let bigCanvas = 0;
                    for (const c of document.querySelectorAll('canvas')) if (c.width > 200 || c.height > 200) bigCanvas++;
                    return bigCanvas === 0 && document.querySelectorAll('svg').length > 25;
                }");
                if (stillPicker)
                {
                    Console.Write("reload ");
                    try { await page.ReloadAsync(new PageReloadOptions { Timeout = 45_000, WaitUntil = WaitUntilState.NetworkIdle }); } catch { }
                    await Task.Delay(3000);
                }
            }
            catch { }
        }

        // Step 3: Wait for board to open — SVG count drops from ~60 to small, or canvas appears
        bool boardIsOpen = false;
        for (int tries = 0; tries < 80 && !boardIsOpen; tries++)
        {
            await Task.Delay(500);
            try
            {
                var status = await page.EvaluateAsync<string>(@"() => {
                    const canvases = document.querySelectorAll('canvas');
                    const svgs = document.querySelectorAll('svg');
                    let bigCanvas = 0, bigSvg = 0;
                    for (const c of canvases) if (c.width > 200 || c.height > 200) bigCanvas++;
                    for (const s of svgs) { const bb = s.getBoundingClientRect(); if (bb.width > 300 && bb.height > 300) bigSvg++; }
                    return JSON.stringify({ total: svgs.length, bigSvg, bigCanvas });
                }");
                var j = System.Text.Json.JsonDocument.Parse(status).RootElement;
                int total = j.GetProperty("total").GetInt32();
                int bigCanvas = j.GetProperty("bigCanvas").GetInt32();
                int bigSvg = j.GetProperty("bigSvg").GetInt32();
                if (tries % 4 == 0) Console.Write($"[{total}s/{bigCanvas}c]");
                if (bigCanvas > 0 || bigSvg > 0 || (total < 20 && total > 0)) boardIsOpen = true;
            }
            catch { }
        }
        Console.Write(boardIsOpen ? " OPEN " : " timeout ");

        // ── Dismiss notice (again — may have appeared after board opened) ─
        try {
            var gotIt3 = page.Locator("button:has-text('Got it')").First;
            if (await gotIt3.CountAsync() > 0) {
                await gotIt3.ClickAsync(new LocatorClickOptions { Timeout = 2000 });
                Console.Write("dismissed-notice "); await Task.Delay(500);
            }
        } catch { }

        // ── Inject canvas 2D interceptor NOW (board canvas already created) ─
        // We inject AFTER the board is open so we don't break picker loading.
        // Ctrl+Shift+H triggers a full canvas redraw → all strokes captured.
        await page.EvaluateAsync(CanvasInterceptorJs);
        try {
            await page.Keyboard.PressAsync("Control+Shift+H");
            await Task.Delay(2000); // wait for zoom animation + full redraw
            Console.Write("fit+redraw ");
        } catch { }
        await Task.Delay(500);

        // Wait for inkGroup SVGs to appear and stabilize in the DOM
        // Use a longer stable window (5 consecutive 500ms reads = 2.5s stable) to ensure
        // the board has finished loading all ink groups before we extract
        int prevInk = 0, stableRuns = 0;
        for (int w = 0; w < 40 && stableRuns < 5; w++)
        {
            await Task.Delay(500);
            var inkNow = await page.EvaluateAsync<int>(
                @"() => Array.from(document.querySelectorAll('svg.inkGroup, svg[class*=""ink ""], svg[class*=""PenStroke""]')).filter(s=>s.getBoundingClientRect().width>0).length");
            if (inkNow > 0 && inkNow >= prevInk) { if (inkNow == prevInk) stableRuns++; else { stableRuns = 0; prevInk = inkNow; } }
            else stableRuns = 0;
        }
        if (prevInk > 0) Console.Write($"ink-stable({prevInk}) ");

        // Extra wait for CSS animations/transitions to complete before extracting.
        await Task.Delay(3000);
        Console.Write("settled ");

        // Wait for the HTML content layer (sticky notes, text boxes) to render — these are
        // React components that appear AFTER the ink. Poll until their count stabilizes.
        int prevHtml = -1, htmlStable = 0;
        for (int w = 0; w < 30 && htmlStable < 4; w++)
        {
            var htmlNow = await page.EvaluateAsync<int>(
                @"() => document.querySelectorAll('.textBoxBackground, .DraftEditor-editorContainer, [class*=""stickyNote""], [class*=""textBox""]').length");
            if (htmlNow == prevHtml) htmlStable++;
            else { htmlStable = 0; prevHtml = htmlNow; }
            await Task.Delay(400);
        }
        if (prevHtml > 0) Console.Write($"html-content({prevHtml}) ");

        // ── Extract the board SVG directly from the DOM ─────────────────────
        // The Whiteboard app renders ink as REAL SVG <path> elements!
        // Find the SVG with the most path/shape elements = the board canvas.
        string resultType = "screenshot-only";
        int    svgPathCount = 0, svgGroupCount = 0;
        double svgWidth = 0, svgHeight = 0;
        string? svgGroupsMeta = null;
        int cropX = 0, cropY = 0, cropW = 0, cropH = 0; // content crop rect for thumbnail
        try
        {
            var svgExtract = await page.EvaluateAsync<string?>(@"async () => {
                const boardSvgs = Array.from(document.querySelectorAll(
                    'svg.inkGroup, svg[class*=""ink ""], svg[class*=""Stroke""], svg[class*=""shape""], ' +
                    'svg[class*=""PenStroke""], svg[class*=""Highlight""], svg[class*=""eraser""]'
                )).filter(s => s.getBoundingClientRect().width > 0);

                // Inline computed fill/stroke on each path so the standalone SVG renders correctly.
                // getComputedStyle(path).fill returns the correct ink color (e.g. rgb(231,18,36)).
                // We use ONLY the element's own computed value — no fallback to parent/svg which
                // would spread the SVG default black fill to all elements.
                function inlineStyles(svgEl) {
                    svgEl.querySelectorAll('path, polyline, line, circle').forEach(el => {
                        const cs = window.getComputedStyle(el);
                        let s = 'fill:' + cs.fill + ';stroke:' + cs.stroke + ';';
                        if (cs.strokeWidth && cs.strokeWidth !== '0px') s += 'stroke-width:' + cs.strokeWidth + ';';
                        if (cs.strokeLinecap  && cs.strokeLinecap  !== 'butt' ) s += 'stroke-linecap:'  + cs.strokeLinecap  + ';';
                        if (cs.strokeLinejoin && cs.strokeLinejoin !== 'miter') s += 'stroke-linejoin:' + cs.strokeLinejoin + ';';
                        if (cs.opacity && cs.opacity !== '1') s += 'opacity:' + cs.opacity + ';';
                        if (cs.fillOpacity && cs.fillOpacity !== '1') s += 'fill-opacity:' + cs.fillOpacity + ';';
                        el.setAttribute('style', s);
                    });
                }

                // Extract relevant CSS rules from page stylesheets to embed in output SVG
                // This is the KEY FIX: the ink colors live in CSS class rules, not computed per-element
                function extractInkCss() {
                    const relevant = ['inkGroup','inkStroke','inkPath','PenStroke','Highlight','eraser','.ink','InteractiveInk'];
                    const rules = [];
                    try {
                        for (const sheet of document.styleSheets) {
                            try {
                                for (const rule of sheet.cssRules || []) {
                                    const t = rule.cssText||'';
                                    // Skip rules with embedded images/SVG in content: - they break CDATA
                                    if (t.indexOf('content:') >= 0 && t.indexOf('url(') >= 0) continue;
                                    if (relevant.some(p => t.indexOf(p) >= 0)) {
                                        rules.push(t.split(']]>').join('] ]>')); // prevent CDATA close
                                    }
                                }
                            } catch(e) {}
                        }
                    } catch(e) {}
                    return rules.join('\n');
                }
                const inkCss = extractInkCss();

                // Capture board background colour. The board background may be a CSS background-color
                // on a large div, OR an SVG fill attribute on a large <rect>. Check both.
                function getBoardBg() {
                    const ww = window.innerWidth, wh = window.innerHeight;
                    function isValidColor(c) {
                        return c && c !== 'rgba(0,0,0,0)' && c !== 'rgba(0, 0, 0, 0)'
                            && c !== 'transparent' && c !== 'rgb(255,255,255)'
                            && c !== 'rgb(255, 255, 255)' && c !== 'none';
                    }
                    // 1. Check CSS background-color on large elements at canvas-centre sample points
                    const pts = [[ww*0.5, wh*0.7],[ww*0.15, wh*0.8],[ww*0.85, wh*0.8],[ww*0.5, wh*0.5]];
                    for (const [x, y] of pts) {
                        let el = document.elementFromPoint(x, y);
                        while (el && el.tagName !== 'BODY') {
                            const bb = el.getBoundingClientRect();
                            if (bb.width > ww * 0.4 && bb.height > wh * 0.25) {
                                const bg = window.getComputedStyle(el).backgroundColor;
                                if (isValidColor(bg)) return bg;
                            }
                            el = el.parentElement;
                        }
                    }
                    // 2. Check SVG fill attribute on any large <rect> element (board canvas background)
                    for (const rect of document.querySelectorAll('rect')) {
                        const bb = rect.getBoundingClientRect();
                        if (bb.width > ww * 0.4 && bb.height > wh * 0.25) {
                            const fill = rect.getAttribute('fill') || window.getComputedStyle(rect).fill;
                            if (isValidColor(fill) && fill !== 'rgb(0,0,0)' && fill !== 'rgb(0, 0, 0)') return fill;
                        }
                    }
                    // 3. Check all elements with inline style background or fill
                    for (const el of document.querySelectorAll('[style]')) {
                        const bb = el.getBoundingClientRect();
                        if (bb.width > ww * 0.4 && bb.height > wh * 0.25) {
                            const bg = el.style.backgroundColor || el.style.fill;
                            if (isValidColor(bg)) return bg;
                        }
                    }
                    return 'rgb(255, 255, 255)';
                }
                const bgColor = getBoardBg();

                // Detect a dot/line grid on the board canvas via its background-image + size.
                // Returns { type:'dots'|'lines'|'none', size:px, color:css }.
                function getBoardGrid() {
                    const ww = window.innerWidth, wh = window.innerHeight;
                    for (const el of document.querySelectorAll('div, canvas')) {
                        const bb = el.getBoundingClientRect();
                        if (bb.width < ww * 0.5 || bb.height < wh * 0.4) continue;
                        const cs = window.getComputedStyle(el);
                        const bi = cs.backgroundImage || '';
                        if (bi.indexOf('radial-gradient') >= 0) {
                            // dot grid
                            const sizeM = (cs.backgroundSize||'').match(/([\d.]+)px/);
                            const colM = bi.match(/rgba?\([^)]+\)/);
                            return { type:'dots', size: sizeM ? Math.round(parseFloat(sizeM[1])) : 24, color: colM ? colM[0] : 'rgba(0,0,0,0.15)' };
                        }
                        if (bi.indexOf('linear-gradient') >= 0 && bi.indexOf('repeat') < 0) {
                            const sizeM = (cs.backgroundSize||'').match(/([\d.]+)px/);
                            const colM = bi.match(/rgba?\([^)]+\)/);
                            return { type:'lines', size: sizeM ? Math.round(parseFloat(sizeM[1])) : 24, color: colM ? colM[0] : 'rgba(0,0,0,0.1)' };
                        }
                    }
                    return { type:'none', size:24, color:'rgba(0,0,0,0.12)' };
                }
                const grid = getBoardGrid();

                // Probe: collect background-image / SVG-pattern hints from large elements
                // to discover how the dot grid is actually rendered.
                const gridProbe = [];
                for (const el of document.querySelectorAll('div, canvas, svg, rect, pattern')) {
                    const bb = el.getBoundingClientRect();
                    if (bb.width < window.innerWidth * 0.4 || bb.height < window.innerHeight * 0.3) continue;
                    const cs = window.getComputedStyle(el);
                    const bi = cs.backgroundImage || '';
                    const tag = el.tagName.toLowerCase();
                    if (bi && bi !== 'none') gridProbe.push(tag + '.' + (el.getAttribute('class')||'').substring(0,25) + ' bgImg=' + bi.substring(0,70));
                    else if (tag === 'canvas') gridProbe.push('CANVAS.' + (el.getAttribute('class')||'').substring(0,25) + ' ' + Math.round(bb.width) + 'x' + Math.round(bb.height));
                    else if (tag === 'pattern') gridProbe.push('PATTERN#' + (el.id||'') + ' ' + el.innerHTML.substring(0,60));
                    if (gridProbe.length > 12) break;
                }

                // Probe: find the reaction pill (small rounded light badge with thumbs-up + count).
                const pillProbe = [];
                for (const el of document.querySelectorAll('[class*=""eaction""], [class*=""adge""], [aria-label*=""reaction"" i], [aria-label*=""Like"" i]')) {
                    const bb = el.getBoundingClientRect();
                    if (bb.width < 8 || bb.width > 120 || bb.height < 8 || bb.height > 60) continue;
                    const cs = window.getComputedStyle(el);
                    const imgs = el.querySelectorAll('img').length;
                    pillProbe.push(el.tagName + '.' + (el.getAttribute('class')||'').substring(0,40)
                        + ' bg=' + cs.backgroundColor + ' radius=' + cs.borderRadius
                        + ' w=' + Math.round(bb.width) + ' h=' + Math.round(bb.height)
                        + ' imgs=' + imgs + ' txt=""' + (el.textContent||'').trim().substring(0,20) + '""');
                    if (pillProbe.length > 15) break;
                }

                // Probe: identify top app-bar / retirement banner chrome to hide before screenshot.
                const chromeProbe = [];
                for (const el of document.querySelectorAll('div, header, nav, section, span')) {
                    const bb = el.getBoundingClientRect();
                    if (bb.width < window.innerWidth * 0.5) continue;
                    if (bb.top > window.innerHeight * 0.15 && bb.bottom < window.innerHeight * 0.85) continue;
                    if (bb.height > window.innerHeight * 0.2) continue; // skip tall containers (the board)
                    const t = (el.textContent||'').trim().substring(0,40);
                    const cls = (el.getAttribute('class')||'').substring(0,45);
                    const role = el.getAttribute('role')||'';
                    chromeProbe.push(el.tagName+' .'+cls+' role='+role+' top='+Math.round(bb.top)+' h='+Math.round(bb.height)+' txt=""'+t+'""');
                    if (chromeProbe.length > 20) break;
                }

                if (boardSvgs.length === 0) {
                    const all = Array.from(document.querySelectorAll('svg'));
                    let best = null, bestScore = 0;
                    for (const s of all) {
                        const bb = s.getBoundingClientRect();
                        const pc = s.querySelectorAll('path,line,polyline,rect,circle,ellipse').length;
                        const score = bb.width * bb.height * Math.max(1, pc);
                        if (score > bestScore && pc > 0) { bestScore = score; best = s; }
                    }
                    if (!best) return null;
                    inlineStyles(best);
                    const bb = best.getBoundingClientRect();
                    let html = best.outerHTML;
                    if (!html.includes('viewBox')) html = html.replace('<svg ', '<svg viewBox=""0 0 ' + bb.width.toFixed(0) + ' ' + bb.height.toFixed(0) + '"" ');
                    if (!html.includes('xmlns=')) html = html.replace('<svg ', '<svg xmlns=""http://www.w3.org/2000/svg"" ');
                    // No CSS injection — colours are inlined via getComputedStyle
                    return JSON.stringify({ html, pc: best.querySelectorAll('path,polyline').length, w: bb.width, h: bb.height, count: 1, groupsMeta: [], cssRules: 0 });
                }

                // Add metadata data-attributes and inline computed styles for standalone SVG rendering
                boardSvgs.forEach((s, i) => {
                    s.setAttribute('data-board-id', window.location.href.match(/wbid=([\w-]+)/)?.[1] || '');
                    s.setAttribute('data-group-index', String(i));
                    s.setAttribute('data-group-class', (s.getAttribute('class')||'').trim());
                    s.setAttribute('data-path-count', String(s.querySelectorAll('path,polyline,line').length));
                    const sty = s.getAttribute('style') || '';
                    s.setAttribute('data-orig-style', sty);
                    // Inline computed styles NOW (while in DOM with full CSS context)
                    inlineStyles(s);
                });

                // !! CRITICAL: snapshot innerHTML NOW, immediately after inlineStyles, before
                // any getBoundingClientRect() calls (which trigger reflow + CSS recalculation)
                // that can cause Whiteboard's React CSS to recalculate ink colors.
                const inkHtmlSnaps = boardSvgs.map(s => s.innerHTML);

                let minX=Infinity, minY=Infinity, maxX=-Infinity, maxY=-Infinity;
                for (const s of boardSvgs) {
                    const bb = s.getBoundingClientRect();
                    minX=Math.min(minX,bb.left); minY=Math.min(minY,bb.top);
                    maxX=Math.max(maxX,bb.right); maxY=Math.max(maxY,bb.bottom);
                }
                const vw = maxX-minX, vh = maxY-minY;
                if (vw<=0||vh<=0) return null;

                const groupsMeta = boardSvgs.map((s,i) => ({
                    index: i, id: s.id||'', classes: (s.getAttribute('class')||'').trim(),
                    pathCount: s.querySelectorAll('path,polyline,line').length,
                    inlineStyle: s.getAttribute('data-orig-style')||'',
                    x: +(s.getBoundingClientRect().left-minX).toFixed(2),
                    y: +(s.getBoundingClientRect().top-minY).toFixed(2),
                    w: +s.getBoundingClientRect().width.toFixed(2),
                    h: +s.getBoundingClientRect().height.toFixed(2)
                }));

                const groups = boardSvgs.map(function(s) {
                    const bb = s.getBoundingClientRect();
                    // KEY FIX: preserve class + style + viewBox from original SVG so CSS variables resolve
                    const cls = s.getAttribute('class') || '';
                    const sty = s.getAttribute('style') || '';
                    const vb  = s.getAttribute('viewBox') || s.getAttribute('viewbox') || '';
                    let extra = '';
                    if (cls) extra += ' class=""' + cls + '""';
                    if (sty) extra += ' style=""' + sty + '""';
                    if (vb)  extra += ' viewBox=""' + vb + '""';
                    return '<svg x=""'+(bb.left-minX).toFixed(2)+'"" y=""'+(bb.top-minY).toFixed(2)+'"" width=""'+bb.width.toFixed(2)+'"" height=""'+bb.height.toFixed(2)+'"" overflow=""visible""'+extra+'>'+s.innerHTML+'</svg>';
                }).join(''); // (used by groupsShifted below with padding)

                const totalPc = boardSvgs.reduce(function(a,s){ return a+s.querySelectorAll('path,polyline,line').length; }, 0);
                // NOTE: CSS CDATA block restored (content:url() rules filtered out, ]]> sanitised).
                const pad = 40;

                // Read the board canvas CSS transform scale (set by Whiteboard for zoom).
                // getBoundingClientRect() respects the transform but CSS font-size does NOT,
                // so font sizes must be multiplied by this scale to match the scaled box sizes.
                function getBoardScale() {
                    let el = boardSvgs.length ? boardSvgs[0] : null;
                    while (el && el.tagName !== 'BODY') {
                        const t = window.getComputedStyle(el).transform;
                        if (t && t !== 'none') {
                            const m = t.match(/^matrix\(([^,]+)/);
                            if (m) { const s = parseFloat(m[1]); if (s > 0.05 && s < 5 && s !== 1) return s; }
                        }
                        el = el.parentElement;
                    }
                    return 1;
                }
                const boardScale = getBoardScale();
                // svgW/H will be recalculated after HTML element capture to include their bounds
                let svgW = (vw + pad*2).toFixed(0), svgH = (vh + pad*2).toFixed(0);
                const styleEl = inkCss ? '<style><![CDATA[\n' + inkCss + '\n]]></style>' : '';

                // ── Capture HTML content elements (sticky notes, text boxes, images, labels) ──
                // These are rendered as HTML/React components outside the SVG ink layer.
                // We embed them as <foreignObject> elements so word-wrap and rich text work.
                // Reconstruct rich text, scaling font sizes by the element's effScale and
                // preserving line breaks (DraftEditor uses one block <div> per line).
                // suppressBold: sticky-note titles report fw=700 in the DOM but render light in
                // the app's font — we drop bold for solid-bg (sticky) elements to match.
                function getStyledHtml(node, scale, suppressBold) {
                    if (!node) return '';
                    if (node.nodeType === 3) {
                        return (node.textContent||'').split('&').join('&amp;').split('<').join('&lt;').split('>').join('&gt;');
                    }
                    if (node.nodeType !== 1) return '';
                    const tag = node.tagName.toLowerCase();
                    if (tag === 'svg' || tag === 'script' || tag === 'style' || tag === 'button') return '';
                    const cs = window.getComputedStyle(node);
                    // Skip visually-hidden / screen-reader-only text (aria labels leaking as visible text)
                    if (cs.visibility === 'hidden' || cs.display === 'none' || cs.opacity === '0') return '';
                    const cls = (node.getAttribute('class')||'').toLowerCase();
                    if (cls.indexOf('screenreader') >= 0 || cls.indexOf('sr-only') >= 0 || cls.indexOf('visually-hidden') >= 0 || cls.indexOf('hiddentext') >= 0) return '';
                    // The clip/1px trick used for accessible-only text
                    const w = parseFloat(cs.width), h = parseFloat(cs.height);
                    if ((w <= 1 && h <= 1) || cs.clip === 'rect(0px, 0px, 0px, 0px)' || cs.clipPath === 'inset(50%)') return '';
                    const disp = cs.display;
                    const isBlock = disp === 'block' || disp === 'flex' || tag === 'div' || tag === 'p';
                    const fw = parseInt(cs.fontWeight) || 400;
                    const fsPx = (parseFloat(cs.fontSize||'16') * scale).toFixed(2);
                    const parts = [
                        (!suppressBold && fw >= 700) ? 'font-weight:'+fw : '',
                        cs.fontStyle && cs.fontStyle !== 'normal' ? 'font-style:'+cs.fontStyle : '',
                        (cs.textDecorationLine && cs.textDecorationLine !== 'none') ? 'text-decoration:'+cs.textDecorationLine : '',
                        cs.color ? 'color:'+cs.color : '',
                        'font-size:'+fsPx+'px',
                        'line-height:1.25'
                    ].filter(Boolean).join(';').split('&').join('&amp;').split('\x22').join('&quot;');
                    let inner = '';
                    for (const ch of node.childNodes) inner += getStyledHtml(ch, scale, suppressBold);
                    if (!inner.trim() && !isBlock) return inner; // drop empty inline wrappers
                    const tagOut = isBlock ? 'div' : 'span';
                    return '<'+tagOut+' style=""'+parts+'"">'+inner+'</'+tagOut+'>';
                }

                // Find the board canvas container (parent of ink groups)
                let canvasEl = boardSvgs[0] ? boardSvgs[0].parentElement : null;
                while (canvasEl && canvasEl !== document.body) {
                    if (canvasEl.querySelectorAll('svg.inkGroup, svg[class*=""ink ""]').length >= Math.min(2, boardSvgs.length)) break;
                    canvasEl = canvasEl.parentElement;
                }
                if (!canvasEl) canvasEl = document.body;

                // Identify the visible canvas VIEWPORT (the clipping container, not the huge
                // transform layer) so C# can screenshot just the canvas — no toolbar/banner.
                (function tagCanvasViewport() {
                    let el = boardSvgs[0] || canvasEl, best = null;
                    while (el && el !== document.body) {
                        const bb = el.getBoundingClientRect();
                        const cs = window.getComputedStyle(el);
                        const clips = cs.overflow === 'hidden' || cs.overflowX === 'hidden' || cs.overflowY === 'hidden' || cs.overflow === 'clip';
                        // viewport-ish and clipping: keep the OUTERMOST such element
                        if (clips && bb.width > window.innerWidth * 0.5 && bb.height > window.innerHeight * 0.4
                            && bb.width <= window.innerWidth + 2 && bb.height <= window.innerHeight + 2) {
                            best = el;
                        }
                        el = el.parentElement;
                    }
                    if (best) best.setAttribute('data-wb-canvas-viewport', '1');
                })();

                const htmlEls = [];
                const seenBounds = new Set();
                const capturedEls = new WeakSet(); // track captured elements to prevent child duplication
                // Track full content bounds in SCREEN coords (start from ink bounds), for thumbnail crop
                let sL = minX, sT = minY, sR = maxX, sB = maxY;

                // ── Reaction pills (👍 count) ─ captured specially: <button class=ReactionPill>
                // has white bg + 30px radius + an <i> thumbs-up icon + a count. We reconstruct it
                // as a white rounded pill with a 👍 emoji and the count number.
                for (const pill of document.querySelectorAll('button[class*=""ReactionPill""], [class*=""ReactionPillContainer""] button')) {
                    const bb = pill.getBoundingClientRect();
                    if (bb.width < 6 || bb.height < 6) continue;
                    if (bb.right < minX - 200 || bb.left > maxX + 200) continue;
                    if (bb.bottom < minY - 200 || bb.top > maxY + 200) continue;
                    // Find the visible count digit (skip the aria-label text)
                    let count = '';
                    for (const n of pill.querySelectorAll('*')) {
                        const t = (n.childNodes.length === 1 && n.firstChild.nodeType === 3) ? (n.textContent||'').trim() : '';
                        if (/^\d+$/.test(t)) { count = t; break; }
                    }
                    if (!count) { const m = (pill.textContent||'').match(/\b(\d+)\b/); if (m) count = m[1]; }
                    const offW = pill.offsetWidth || bb.width;
                    const effScale = offW > 0 ? (bb.width / offW) : (boardScale || 1);
                    const cs = window.getComputedStyle(pill);
                    capturedEls.add(pill);
                    htmlEls.push({
                        isPill: true, pillCount: count || '',
                        x: +(bb.left - minX + pad).toFixed(1), y: +(bb.top - minY + pad).toFixed(1),
                        w: +bb.width.toFixed(1), h: +bb.height.toFixed(1), effScale: +effScale.toFixed(4),
                        radius: cs.borderRadius, fontFamily: cs.fontFamily
                    });
                    sL = Math.min(sL, bb.left); sT = Math.min(sT, bb.top);
                    sR = Math.max(sR, bb.right); sB = Math.max(sB, bb.bottom);
                }

                for (const el of canvasEl.querySelectorAll('div, p, span, img')) {
                    if (el.closest('svg')) continue; // skip elements inside SVG
                    // Skip if an ancestor element was already captured (prevents duplicate sticky note text)
                    let ancestorCaptured = false;
                    let anc = el.parentElement;
                    while (anc && anc !== document.body) {
                        if (capturedEls.has(anc)) { ancestorCaptured = true; break; }
                        anc = anc.parentElement;
                    }
                    if (ancestorCaptured) continue;
                    const bb = el.getBoundingClientRect();
                    if (bb.width < 10 || bb.height < 10) continue;
                    if (bb.width > window.innerWidth * 0.85) continue; // skip full-width UI chrome
                    if (bb.right < minX - 200 || bb.left > maxX + 200) continue;
                    if (bb.bottom < minY - 200 || bb.top > maxY + 200) continue;
                    const cs = window.getComputedStyle(el);
                    const bg = cs.backgroundColor;
                    // Any colour with alpha 0 is transparent (e.g. rgba(255,255,255,0) on text boxes)
                    const alphaZero = /rgba\([^)]*,\s*0\s*\)$/.test(bg);
                    const isTransparent = !bg || bg === 'transparent' || alphaZero || bg === 'rgba(0, 0, 0, 0)';
                    const isWhite = bg === 'rgb(255, 255, 255)';
                    const bgImg = cs.backgroundImage && cs.backgroundImage !== 'none' ? cs.backgroundImage : '';
                    const hasGradient = bgImg.indexOf('gradient') >= 0;
                    const hasBg = (!isTransparent && !isWhite) || hasGradient;
                    const isImg = el.tagName === 'IMG';
                    const text = el.innerText?.trim() || '';
                    if (!hasBg && !text && !isImg) continue;
                    // Skip transparent containers — captured more precisely by their children.
                    // BUT keep bg-coloured elements (sticky notes, shape labels) even with children.
                    if (!hasBg && !isImg) {
                        const meaningfulChildren = Array.from(el.querySelectorAll('div,p,span,img')).filter(c => {
                            const cb = c.getBoundingClientRect(); return cb.width > 10 && cb.height > 10;
                        });
                        if (meaningfulChildren.length > 0) continue;
                    }
                    // Deduplicate by bounds
                    const bkey = Math.round(bb.left)+','+Math.round(bb.top)+','+Math.round(bb.width)+','+Math.round(bb.height);
                    if (seenBounds.has(bkey)) continue;
                    // Sticky notes have a solid (opaque) background colour; suppress their bold.
                    const isSticky = !isTransparent && !isWhite;
                    seenBounds.add(bkey);
                    capturedEls.add(el); // register so its children are skipped
                    // Extend screen-space content bounds (for thumbnail crop matching)
                    sL = Math.min(sL, bb.left); sT = Math.min(sT, bb.top);
                    sR = Math.max(sR, bb.right); sB = Math.max(sB, bb.bottom);
                    // Measure effective scale: getBoundingClientRect is post-transform (scaled),
                    // offsetWidth is the pre-transform layout width. Their ratio = the true
                    // cumulative scale from ALL nested CSS transforms — no DOM-walking guesswork.
                    const offW = el.offsetWidth || bb.width;
                    const offH = el.offsetHeight || bb.height;
                    const effScale = offW > 0 ? (bb.width / offW) : (boardScale || 1);
                    htmlEls.push({
                        isImg, src: isImg ? el.src : null,
                        x: +(bb.left - minX + pad).toFixed(1),
                        y: +(bb.top  - minY + pad).toFixed(1),
                        w: +bb.width.toFixed(1), h: +bb.height.toFixed(1),
                        bg: hasBg ? bg : 'transparent',
                        bgImage: cs.backgroundImage && cs.backgroundImage !== 'none' ? cs.backgroundImage : '',
                        color: cs.color, fontSize: cs.fontSize, effScale: +effScale.toFixed(4),
                        fontFamily: cs.fontFamily, fontWeight: cs.fontWeight,
                        textAlign: cs.textAlign, borderRadius: cs.borderRadius, padding: cs.padding,
                        border: (cs.borderTopWidth && parseFloat(cs.borderTopWidth) > 0) ? (cs.borderTopWidth + ' solid ' + cs.borderTopColor) : '',
                        isSticky: isSticky,
                        boxShadow: cs.boxShadow,
                        // Debug fields
                        dbgTag: el.tagName, dbgClass: (el.getAttribute('class')||'').substring(0,60),
                        dbgOffW: offW, dbgOffH: offH, dbgText: text.substring(0,40),
                        styledHtml: isImg ? null : getStyledHtml(el, effScale, isSticky)
                    });
                }

                function htmlElToFo(e) {
                    if (e.isPill) {
                        // Reconstruct the reaction pill: white rounded badge with 👍 + count.
                        const ph = e.h;                     // pill height in px
                        const fs = (ph * 0.62).toFixed(1);  // font/emoji size relative to pill height
                        const rad = Math.max(ph/2, parseFloat(e.radius)||ph/2).toFixed(1);
                        const cnt = (e.pillCount||'').split('&').join('&amp;').split('<').join('&lt;');
                        const pillStyle = 'display:flex;align-items:center;justify-content:center;gap:'+(ph*0.15).toFixed(1)+'px;'
                            + 'width:'+e.w+'px;height:'+ph+'px;background:#fff;border:1px solid rgba(0,0,0,0.12);'
                            + 'border-radius:'+rad+'px;box-sizing:border-box;padding:0 '+(ph*0.2).toFixed(1)+'px;'
                            + 'font-family:'+(e.fontFamily||'sans-serif')+';font-size:'+fs+'px;line-height:1;color:#323130;'
                            + 'box-shadow:0 1px 2px rgba(0,0,0,0.15)';
                        return '<foreignObject x=""'+e.x+'"" y=""'+e.y+'"" width=""'+(e.w+8)+'"" height=""'+(e.h+8)+'"">' +
                               '<div xmlns=""http://www.w3.org/1999/xhtml"" style=""'+pillStyle.split('&').join('&amp;').split('\x22').join('&quot;')+'"">' +
                               '<span>\uD83D\uDC4D</span>' + (cnt ? '<span>'+cnt+'</span>' : '') + '</div>' +
                               '</foreignObject>';
                    }
                    if (e.isImg) {
                        // e.dataUri was pre-fetched to a base64 data: URI (blob/https/svg all resolved).
                        if (!e.dataUri) return '';
                        return '<image x=""'+e.x+'"" y=""'+e.y+'"" width=""'+e.w+'"" height=""'+e.h+'"" preserveAspectRatio=""xMidYMid meet"" href=""'+e.dataUri+'"" />';
                    }
                    // Fonts are pre-scaled in getStyledHtml, so NO transform here.
                    // Border-radius and padding are scaled to match.
                    const scale = e.effScale && e.effScale > 0.02 ? e.effScale : 1;
                    const hasShadow = e.boxShadow && e.boxShadow !== 'none' && e.boxShadow !== '';
                    const filterAttr = hasShadow ? ' filter=""url(#foShadow)""' : '';
                    const cssColor = (e.color||'').split('&').join('&amp;').split('\x22').join('&quot;');
                    const scaledRadius = (parseFloat(e.borderRadius||'0') * scale).toFixed(1) + 'px';
                    const scaledPad = (e.padding||'0px').split(' ').map(p => (parseFloat(p)*scale).toFixed(1)+'px').join(' ');
                    // Centre-aligned text (shape labels): use flexbox to centre both axes
                    const isCentered = e.textAlign === 'center';
                    const alignCss = isCentered
                        ? 'display:flex;flex-direction:column;align-items:center;justify-content:center;text-align:center'
                        : 'text-align:' + (e.textAlign || 'left');
                    // Sticky notes: synthetic top→bottom gradient (lighter top, darker bottom) + 1px darker border.
                    function shade(rgb, factor) {
                        const m = (rgb||'').match(/(\d+)\s*,\s*(\d+)\s*,\s*(\d+)/);
                        if (!m) return rgb;
                        const r = Math.max(0, Math.min(255, Math.round(+m[1]*factor)));
                        const g = Math.max(0, Math.min(255, Math.round(+m[2]*factor)));
                        const b = Math.max(0, Math.min(255, Math.round(+m[3]*factor)));
                        return 'rgb('+r+','+g+','+b+')';
                    }
                    let bgCss, borderCss = e.border ? ('border:' + e.border) : '';
                    if (e.isSticky) {
                        const topCol = shade(e.bg, 1.04);   // slightly lighter top
                        const botCol = shade(e.bg, 0.88);   // darker bottom
                        bgCss = 'background:linear-gradient(to bottom, '+topCol+' 0%, '+e.bg+' 45%, '+botCol+' 100%)';
                        borderCss = 'border:1px solid ' + shade(e.bg, 0.82);
                    } else if (e.gradientDataUri) {
                        bgCss = 'background-color:'+e.bg+';background-image:url('+e.gradientDataUri+');background-size:cover';
                    } else {
                        bgCss = 'background-color:'+e.bg;
                    }
                    const st = [bgCss,'color:'+cssColor,
                        'font-family:'+e.fontFamily,
                        'border-radius:'+scaledRadius,'padding:'+scaledPad,
                        borderCss, alignCss,
                        // Regular left-aligned text: each DraftEditor line is an explicit block, so
                        // prevent re-wrapping (the app font Aptos is tighter than SVG fallbacks).
                        (!isCentered && !e.isSticky) ? 'white-space:nowrap' : '',
                        'box-sizing:border-box','overflow:visible',
                        'width:'+(e.shapeMatched ? e.w : (isCentered ? (e.w+16) : e.w))+'px',
                        (e.shapeMatched ? 'height:'+e.h+'px' : 'min-height:'+e.h+'px')]
                        .filter(Boolean).join(';').split('&').join('&amp;').split('\x22').join('&quot;');
                    // Expand the foreignObject to avoid clipping. Shape labels use the shape's exact
                    // bounds (text centres within the shape). Other centred text expands symmetrically;
                    // left text expands rightward (with nowrap).
                    const foX = e.shapeMatched ? e.x : (isCentered ? (e.x - 8) : e.x);
                    const foW = e.shapeMatched ? e.w : (isCentered ? (e.w + 16) : (e.w + 30));
                    const foH = e.shapeMatched ? e.h : (e.h + 16);
                    return '<foreignObject x=""'+foX.toFixed(1)+'"" y=""'+e.y+'"" width=""'+foW.toFixed(1)+'"" height=""'+foH+'""'+filterAttr+'>' +
                           '<div xmlns=""http://www.w3.org/1999/xhtml"" style=""'+st+'"">'+  (e.styledHtml||'') + '</div>' +
                           '</foreignObject>';
                }

                // Pre-fetch all image sources (blob:, https:, data:) to self-contained base64 data URIs.
                // This makes the archive fully offline-capable. Runs async (function is async).
                async function fetchToDataUri(url) {
                    try {
                        const resp = await fetch(url);
                        const blob = await resp.blob();
                        return await new Promise((resolve) => {
                            const reader = new FileReader();
                            reader.onloadend = () => resolve(reader.result);
                            reader.onerror = () => resolve(null);
                            reader.readAsDataURL(blob);
                        });
                    } catch(err) { return null; }
                }
                for (const e of htmlEls) {
                    if (e.isImg && e.src) {
                        const du = await fetchToDataUri(e.src);
                        // XML-escape any & in the data URI (base64 has none, but be safe)
                        e.dataUri = du ? du.split('&').join('&amp;') : null;
                    }
                    // Fetch sticky note gradient/texture background-image (url(...)) to a data URI
                    if (!e.isImg && e.bgImage && e.bgImage.indexOf('url(') >= 0) {
                        const m = e.bgImage.match(/url\(([""']?)([^""')]+)\1\)/);
                        if (m && m[2]) {
                            const du = await fetchToDataUri(m[2]);
                            e.gradientDataUri = du ? du.split('&').join('&amp;') : null;
                        }
                    }
                }
                // Associate centred shape labels with their shape ink group so the text centres
                // within the SHAPE bounds, not within the text's own tight bounding box.
                // groupsMeta bounds are in UNPADDED space; htmlEls x/y are in PADDED space (+pad).
                const shapeGroups = groupsMeta.filter(g => /(^|\s)shape(\s|$)/.test(g.classes || ''));
                for (const e of htmlEls) {
                    if (e.isImg || e.textAlign !== 'center') continue;
                    const cx = e.x - pad + e.w/2;   // text centre, unpadded space
                    const cy = e.y - pad + e.h/2;
                    let best = null, bestArea = Infinity;
                    for (const g of shapeGroups) {
                        if (cx >= g.x && cx <= g.x+g.w && cy >= g.y && cy <= g.y+g.h && g.w*g.h < bestArea) {
                            bestArea = g.w*g.h; best = g;
                        }
                    }
                    if (best) {
                        e.x = +(best.x + pad).toFixed(1); e.y = +(best.y + pad).toFixed(1);
                        e.w = +best.w.toFixed(1);          e.h = +best.h.toFixed(1);
                        e.shapeMatched = true;
                    }
                }
                // Split overlay by z-order: bg-coloured elements (sticky notes) and images go
                // UNDER the ink strokes; text labels go OVER the ink so shape/text labels are visible.
                const underEls = htmlEls.filter(e => e.isImg || (e.bg && e.bg !== 'transparent'));
                const overEls  = htmlEls.filter(e => !e.isImg && (!e.bg || e.bg === 'transparent'));
                const htmlUnder = underEls.map(htmlElToFo).join('');
                const htmlOver  = overEls.map(htmlElToFo).join('');

                // Shift ink groups by the padding offset, using pre-snapshotted innerHTML
                const groupsShifted = boardSvgs.map(function(s, i) {
                    const bb = s.getBoundingClientRect();
                    const cls = s.getAttribute('class') || '';
                    const sty = s.getAttribute('style') || '';
                    let vb  = s.getAttribute('viewBox') || s.getAttribute('viewbox') || '';
                    // Shapes (rect/ellipse/connector) have NO viewBox and their path coords are in
                    // intrinsic units (e.g. a 152-unit circle). Without a viewBox the wrapper width
                    // does NOT scale the content, so it renders oversized. Synthesize a viewBox from
                    // the element's intrinsic bounding box so width/height scale it correctly.
                    if (!vb) {
                        try {
                            const bx = s.getBBox();
                            if (bx && bx.width > 0 && bx.height > 0) {
                                vb = bx.x.toFixed(2)+' '+bx.y.toFixed(2)+' '+bx.width.toFixed(2)+' '+bx.height.toFixed(2);
                            }
                        } catch (err) {}
                    }
                    let extra = '';
                    if (cls) extra += ' class=""' + cls + '""';
                    if (sty) extra += ' style=""' + sty + '""';
                    if (vb)  extra += ' viewBox=""' + vb + '""';
                    return '<svg x=""'+(bb.left-minX+pad).toFixed(2)+'"" y=""'+(bb.top-minY+pad).toFixed(2)+'"" width=""'+bb.width.toFixed(2)+'"" height=""'+bb.height.toFixed(2)+'"" overflow=""visible""'+extra+'>'+inkHtmlSnaps[i]+'</svg>';
                }).join('');
                // Expand SVG viewBox to cover HTML element positions too (some may be outside inkGroup bounds)
                if (htmlEls.length) {
                    const hRight = Math.max.apply(null, htmlEls.map(e => e.x + e.w + pad));
                    const hBottom = Math.max.apply(null, htmlEls.map(e => e.y + e.h + pad));
                    if (hRight  > +svgW) svgW = hRight.toFixed(0);
                    if (hBottom > +svgH) svgH = hBottom.toFixed(0);
                }
                // Grid layer: the app draws the grid on a WebGL/2D canvas (not extractable as vector),
                // so synthesize a dot grid as a toggleable <g id=""grid-layer"">.
                // MEASURED from the app screenshot: dots are screen-fixed at 12px CSS spacing
                // (24px in the 2x capture), NOT scaled by board zoom.
                const gSize = '12';
                const gCol = grid.color && grid.color !== 'none' ? grid.color : 'rgba(0,0,0,0.14)';
                const gType = grid.type === 'lines' ? 'lines' : 'dots'; // default to dots
                let gridDefs = '', gridLayer = '';
                if (gType === 'lines') {
                    gridDefs = '<pattern id=""wbGrid"" width=""'+gSize+'"" height=""'+gSize+'"" patternUnits=""userSpaceOnUse""><path d=""M '+gSize+' 0 L 0 0 0 '+gSize+'"" fill=""none"" stroke=""'+gCol+'"" stroke-width=""1""/></pattern>';
                } else {
                    gridDefs = '<pattern id=""wbGrid"" width=""'+gSize+'"" height=""'+gSize+'"" patternUnits=""userSpaceOnUse""><circle cx=""1"" cy=""1"" r=""0.9"" fill=""'+gCol+'""/></pattern>';
                }
                // Toggleable layer: hide by setting display:none on #grid-layer
                gridLayer = '<g id=""grid-layer"" data-layer=""grid""><rect width=""'+svgW+'"" height=""'+svgH+'"" fill=""url(#wbGrid)""/></g>';
                // SVG layers: bg colour → grid → sticky notes/images → ink strokes → text labels (top)
                const combined = '<svg xmlns=""http://www.w3.org/2000/svg"" viewBox=""0 0 '+svgW+' '+svgH+'"" width=""100%"" height=""100%"" preserveAspectRatio=""xMidYMid meet"">' + styleEl +
                    '<defs><filter id=""foShadow"" x=""-10%"" y=""-10%"" width=""130%"" height=""130%""><feDropShadow dx=""2"" dy=""3"" stdDeviation=""4"" flood-color=""rgba(0,0,0,0.18)""/></filter>' + gridDefs + '</defs>' +
                    '<rect width=""'+svgW+'"" height=""'+svgH+'"" fill=""'+bgColor+'""/>' + gridLayer + htmlUnder + groupsShifted + htmlOver + '</svg>';
                return JSON.stringify({ html: combined, pc: totalPc, w: +svgW, h: +svgH, count: boardSvgs.length, groupsMeta, cssRules: inkCss ? inkCss.split('\n').length : 0, bgColor, htmlCount: htmlEls.length, boardScale,
                    cropX: Math.max(0, Math.floor(sL - 20)), cropY: Math.max(0, Math.floor(sT - 20)), cropW: Math.ceil(sR - sL + 40), cropH: Math.ceil(sB - sT + 40),
                    gridType: grid.type, gridSize: grid.size, gridColor: grid.color,
                    gridProbe: gridProbe,
                    pillProbe: pillProbe,
                    chromeProbe: chromeProbe,
                    debug: htmlEls.map(e => ({ tag: e.dbgTag, cls: e.dbgClass, text: e.dbgText, isImg: e.isImg, w: e.w, h: e.h, offW: e.dbgOffW, offH: e.dbgOffH, effScale: e.effScale, fontSize: e.fontSize, fontWeight: e.fontWeight, bg: e.bg, bgImage: e.bgImage ? e.bgImage.substring(0,80) : '', styledLen: (e.styledHtml||'').length, styledSample: (e.styledHtml||'').substring(0,120) })) });
            }");

            if (!string.IsNullOrEmpty(svgExtract))
            {
                var j       = System.Text.Json.JsonDocument.Parse(svgExtract).RootElement;
                var svgHtml = j.GetProperty("html").GetString();
                svgPathCount  = j.GetProperty("pc").GetInt32();
                svgWidth      = j.GetProperty("w").GetDouble();
                svgHeight     = j.GetProperty("h").GetDouble();
                svgGroupCount = j.TryGetProperty("count", out var cnt) ? cnt.GetInt32() : 1;
                svgGroupsMeta = j.TryGetProperty("groupsMeta", out var gm) ? gm.GetRawText() : null;
                var cssRules  = j.TryGetProperty("cssRules",   out var cr) ? cr.GetInt32()   : 0;
                var htmlCount = j.TryGetProperty("htmlCount",   out var hc) ? hc.GetInt32()   : 0;
                Console.Write($"svg-groups:{svgGroupCount} paths:{svgPathCount}({svgWidth:F0}x{svgHeight:F0}) css:{cssRules} html:{htmlCount} ");
                cropX = j.TryGetProperty("cropX", out var cx) ? cx.GetInt32() : 0;
                cropY = j.TryGetProperty("cropY", out var cy2) ? cy2.GetInt32() : 0;
                cropW = j.TryGetProperty("cropW", out var cw) ? cw.GetInt32() : 0;
                cropH = j.TryGetProperty("cropH", out var ch2) ? ch2.GetInt32() : 0;
                var gridType = j.TryGetProperty("gridType", out var gt) ? gt.GetString() : "?";
                Console.Write($"grid:{gridType} crop:{cropX},{cropY},{cropW}x{cropH} ");
                if (j.TryGetProperty("gridProbe", out var gp))
                    File.WriteAllText(Path.Combine(boardDir, "board-gridprobe.json"), gp.GetRawText());
                if (j.TryGetProperty("pillProbe", out var pp))
                    File.WriteAllText(Path.Combine(boardDir, "board-pillprobe.json"), pp.GetRawText());
                if (j.TryGetProperty("chromeProbe", out var chp))
                    File.WriteAllText(Path.Combine(boardDir, "board-chromeprobe.json"), chp.GetRawText());
                // Write debug info for inspection
                if (j.TryGetProperty("debug", out var dbg))
                    File.WriteAllText(Path.Combine(boardDir, "board-debug.json"), dbg.GetRawText());
                if (!string.IsNullOrEmpty(svgHtml) && svgPathCount > 0)
                {
                    File.WriteAllText(Path.Combine(boardDir, "board-canvas.svg"), svgHtml);
                    resultType = $"svg-dom({svgPathCount}paths)";
                }
            }
        }
        catch (Exception ex) { Console.Write($"[dom-err:{ex.Message[..Math.Min(20,ex.Message.Length)]}] "); }

        // ── Screenshot (PNG) ──────────────────────────────────────────────
        // Hide specific chrome by class (identified via chromeProbe): top app/shell bar,
        // 'view all' app bar, retirement message banner, and bottom tools dock. Also hide any
        // small floating control in the bottom-right corner (the zoom/pan status control).
        await page.EvaluateAsync(@"() => {
            const sel = [
                '[class*=""showShellHeader""]', '[class*=""shellHeader""]', '[role=""banner""]',
                '[class*=""appBar""]', '[class*=""appBarContainer""]',
                '[class*=""boardPickerMessageBanner""]', '[class*=""ms-MessageBar""]',
                '[class*=""toolsDockStack""]', '[class*=""toolbar""]', '[class*=""ribbon""]',
                '[class*=""toast""]', '[class*=""dialog""]',
                '[class*=""canvasControl""]', '[class*=""statusBar""]',
                '[aria-label*=""Zoom""]', '[aria-label*=""zoom""]'
            ];
            document.querySelectorAll(sel.join(',')).forEach(el => el.style.visibility = 'hidden');
            // Corner sweep: hide small fixed/absolute controls in the bottom-right corner.
            const W = window.innerWidth, H = window.innerHeight;
            document.querySelectorAll('*').forEach(el => {
                const cs = getComputedStyle(el);
                if (cs.position !== 'fixed' && cs.position !== 'absolute') return;
                const b = el.getBoundingClientRect();
                if (b.width <= 0 || b.height <= 0 || b.width > 420 || b.height > 220) return;
                if (b.right > W - 300 && b.bottom > H - 160 && b.left > W - 460 && b.top > H - 320)
                    el.style.visibility = 'hidden';
            });
        }");
        await Task.Delay(300);
        // Viewport screenshot (chrome hidden above). Element-level capture of the canvas
        // viewport was unreliable — it grabbed a transparent/white interaction overlay.
        // Capture to a byte buffer (not a Path) so the browser capture is decoupled from disk
        // I/O — writing straight to a slow/synced folder (e.g. OneDrive) can otherwise hang the
        // screenshot call. Generous timeout + one retry; degrade gracefully so a slow board
        // still keeps its vector SVG instead of failing the whole board.
        byte[]? shotBytes = null;
        for (int attempt = 0; attempt < 2 && shotBytes == null; attempt++)
        {
            try
            {
                shotBytes = await page.ScreenshotAsync(new PageScreenshotOptions
                {
                    FullPage = false, Type = ScreenshotType.Png, Timeout = 60_000
                });
            }
            catch (Exception shotEx)
            {
                Console.Write($" [shot-retry:{shotEx.Message[..Math.Min(15, shotEx.Message.Length)]}]");
                try { await page.EvaluateAsync("() => window.scrollTo(0, 0)"); } catch { }
                await Task.Delay(1500);
            }
        }
        bool shotOk = shotBytes != null;
        if (shotOk)
        {
            try { File.WriteAllBytes(Path.Combine(boardDir, "board-screenshot.png"), shotBytes!); }
            catch { shotOk = false; }
        }
        // Crop the uniform white margins (top/bottom) left where hidden chrome preserved layout.
        // The board background is coloured, so any fully-white edge rows are chrome and safe to trim.
        if (shotOk)
        try
        {
            var shotPath = Path.Combine(boardDir, "board-screenshot.png");
            byte[]? croppedBytes = null;
            using (var bmp = new Bitmap(shotPath))
            {
                int W = bmp.Width, H = bmp.Height, step = Math.Max(1, W / 200);
                bool RowWhite(int y)
                {
                    int white = 0, total = 0;
                    for (int x = 0; x < W; x += step)
                    {
                        var p = bmp.GetPixel(x, y); total++;
                        if (p.R >= 248 && p.G >= 248 && p.B >= 248) white++;
                    }
                    return white >= total * 0.995;
                }
                int top = 0; while (top < H - 1 && RowWhite(top)) top++;
                int bottom = H - 1; while (bottom > top && RowWhite(bottom)) bottom--;
                int newH = bottom - top + 1;
                if ((top > 0 || bottom < H - 1) && newH > 50)
                {
                    using var cropped = new Bitmap(W, newH);
                    using (var g = Graphics.FromImage(cropped))
                        g.DrawImage(bmp, new Rectangle(0, 0, W, newH), new Rectangle(0, top, W, newH), GraphicsUnit.Pixel);
                    using var ms = new MemoryStream();
                    cropped.Save(ms, ImageFormat.Png);
                    croppedBytes = ms.ToArray();
                }
            }
            if (croppedBytes != null) File.WriteAllBytes(shotPath, croppedBytes);
        }
        catch { /* keep uncropped screenshot on any failure */ }
        Console.Write(shotOk ? $"{resultType} + screenshot✓" : $"{resultType} + screenshot✗(skipped)");

        // ── Embed screenshot PNG as hidden base64 layer in board-canvas.svg ─
        var canvasSvgPath = Path.Combine(boardDir, "board-canvas.svg");
        if (File.Exists(canvasSvgPath) && File.Exists(Path.Combine(boardDir, "board-screenshot.png")))
        {
            try
            {
                var pngBytes   = File.ReadAllBytes(Path.Combine(boardDir, "board-screenshot.png"));
                var pngB64     = Convert.ToBase64String(pngBytes);
                var svgContent = File.ReadAllText(canvasSvgPath);
                var vbMatch    = System.Text.RegularExpressions.Regex.Match(svgContent, @"viewBox=""0 0 (\d+) (\d+)""");
                if (vbMatch.Success)
                {
                    var svgW2 = vbMatch.Groups[1].Value;
                    var svgH2 = vbMatch.Groups[2].Value;

                    var pngImg = $"<image id=\"wb-screenshot\" x=\"0\" y=\"0\" width=\"{svgW2}\" height=\"{svgH2}\" " +
                                 $"preserveAspectRatio=\"xMidYMid meet\" visibility=\"hidden\" " +
                                 $"href=\"data:image/png;base64,{pngB64}\"/>";
                    svgContent = System.Text.RegularExpressions.Regex.Replace(
                        svgContent, @"(<rect[^/]*/?>)", m => m.Value + pngImg);
                    File.WriteAllText(canvasSvgPath, svgContent);
                    Console.Write($" +hidden-png({pngBytes.Length/1024}KB)✓");

                    // Pixel-sample background colour from the screenshot if JS returned white.
                    // Sample from bottom-left corner of image (likely just canvas background).
                    if (svgContent.Contains("fill=\"rgb(255, 255, 255)\"") || svgContent.Contains("fill=\"white\""))
                    {
                        try
                        {
                            using var bmp = new System.Drawing.Bitmap(
                                new System.IO.MemoryStream(pngBytes));
                            int sx = (int)(bmp.Width  * 0.04);
                            int sy = (int)(bmp.Height * 0.86);
                            var px = bmp.GetPixel(sx, sy);
                            // Only use if clearly non-white (board background colour)
                            if (px.R < 248 || px.G < 248 || px.B < 248)
                            {
                                var cssCol = $"rgb({px.R}, {px.G}, {px.B})";
                                var patched = svgContent
                                    .Replace("fill=\"rgb(255, 255, 255)\"", $"fill=\"{cssCol}\"", StringComparison.Ordinal)
                                    .Replace("fill=\"white\"", $"fill=\"{cssCol}\"", StringComparison.Ordinal);
                                File.WriteAllText(canvasSvgPath, patched);
                                Console.Write($" bg={cssCol}✓");
                            }
                        }
                        catch { /* System.Drawing not available on this platform */ }
                    }
                }
            }
            catch (Exception pex) { Console.Write($" png-err({pex.Message[..Math.Min(20,pex.Message.Length)]})"); }
        }

        // ── board-compare.html — flip-book comparison viewer ─────────────
        // Loads both the screenshot PNG and board-canvas.svg, overlaid at the
        // same scale. Press Space / click to toggle between the two views.
        // Use the hidden wb-screenshot layer toggle for in-SVG overlay mode.
        try
        {
            var comparePath = Path.Combine(boardDir, "board-compare.html");
            var compareHtml = $$"""
<!DOCTYPE html>
<html lang="en">
<head>
<meta charset="UTF-8"/>
<title>Compare: {{boardId}}</title>
<style>
*{margin:0;padding:0;box-sizing:border-box}
body{background:#111;color:#eee;font-family:system-ui,sans-serif;height:100vh;display:flex;flex-direction:column;overflow:hidden}
#toolbar{display:flex;align-items:center;gap:10px;padding:6px 12px;background:#1e1e2e;flex-shrink:0;border-bottom:1px solid #313244}
#mode-label{font-size:14px;font-weight:600;min-width:170px;color:#cdd6f4}
.btn{padding:4px 12px;border-radius:5px;border:1px solid #444;background:#313244;color:#cdd6f4;cursor:pointer;font-size:12px;transition:all .15s}
.btn:hover{background:#45475a}.btn.active{background:#89b4fa;color:#1e1e2e;border-color:#89b4fa}
#hint{font-size:11px;color:#6c7086;margin-left:auto}
#canvas{flex:1;display:flex;align-items:center;justify-content:center;overflow:hidden;position:relative}
/* <img> for PNG; iframe for SVG (needed for foreignObject/sticky notes to render) */
.view-img{max-width:100%;max-height:100%;object-fit:contain;display:none}
/* Both iframes fill the full canvas area using absolute positioning */
.view-frame{position:absolute;inset:0;width:100%;height:100%;border:none;display:none;background:transparent}
#flash{position:absolute;bottom:12px;left:50%;transform:translateX(-50%);
  background:rgba(0,0,0,.72);color:#cdd6f4;padding:4px 16px;border-radius:20px;
  font-size:12px;pointer-events:none;opacity:0;transition:opacity .35s}
#flash.show{opacity:1}
</style>
</head>
<body>
<div id="toolbar">
  <span id="mode-label">📸 Original (PNG)</span>
  <button class="btn active" id="btn-png"  onclick="show('png')">PNG</button>
  <button class="btn"        id="btn-svg"  onclick="show('svg')">SVG (vector)</button>
  <button class="btn"        id="btn-over" onclick="show('overlay')">Overlay</button>
  <span id="hint">Space = toggle PNG↔SVG &nbsp;|&nbsp; O = overlay &nbsp;|&nbsp; S/H = show/hide PNG in overlay</span>
</div>
<div id="canvas">
  <img  id="png-img"      class="view-img" src="board-screenshot.png" style="display:block"/>
  <iframe id="svg-frame"  class="view-frame" src="about:blank"></iframe>
  <iframe id="overlay-frame" class="view-frame" src="about:blank"></iframe>
  <div id="flash"></div>
</div>
<script>
let mode='png', svgLoaded=false, overlayLoaded=false;
const labels={png:'📸 Original (PNG)',svg:'🔷 SVG (vector + HTML)',overlay:'🔀 Overlay (PNG in SVG)'};

function show(m){
  mode=m;
  document.getElementById('mode-label').textContent=labels[m]||m;
  ['png','svg','over'].forEach(x=>document.getElementById('btn-'+x)?.classList.remove('active'));
  document.getElementById('btn-'+(m==='overlay'?'over':m))?.classList.add('active');
  document.getElementById('png-img').style.display        = m==='png'     ? 'block':'none';
  document.getElementById('svg-frame').style.display      = m==='svg'     ? 'block':'none';
  document.getElementById('overlay-frame').style.display  = m==='overlay' ? 'block':'none';
  if(m==='svg' && !svgLoaded){
    document.getElementById('svg-frame').src='board-canvas.svg';
    svgLoaded=true;
    document.getElementById('svg-frame').addEventListener('load',()=>{
      // Set SVG to 100% so it scales to fill the iframe via viewBox
      const doc2=document.getElementById('svg-frame').contentDocument;
      const svg2=doc2&&doc2.querySelector('svg');
      if(svg2){
        svg2.setAttribute('width','100%');
        svg2.setAttribute('height','100%');
        svg2.setAttribute('preserveAspectRatio','xMidYMid meet');
        // Also set body/html of iframe to fill frame
        const b=doc2.body; const h=doc2.documentElement;
        if(b){b.style.cssText='margin:0;padding:0;background:transparent;width:100%;height:100%;overflow:hidden';}
        if(h){h.style.cssText='margin:0;padding:0;width:100%;height:100%;overflow:hidden';}
      }
    },{once:true});
  }
  if(m==='overlay'){
    if(!overlayLoaded){
      document.getElementById('overlay-frame').src='board-canvas.svg';
      overlayLoaded=true;
      document.getElementById('overlay-frame').addEventListener('load',()=>showPngInSvg(),{once:true});
    } else { showPngInSvg(); }
  }
  flash(labels[m]||m);
}

function getSvgDoc(id){ try{ return document.getElementById(id||'overlay-frame').contentDocument; }catch(e){ return null; } }
function showPngInSvg(){ getSvgDoc('overlay-frame')?.getElementById('wb-screenshot')?.setAttribute('visibility','visible'); }
function hidePngInSvg(){ getSvgDoc('overlay-frame')?.getElementById('wb-screenshot')?.setAttribute('visibility','hidden'); }

function flash(msg){
  const el=document.getElementById('flash');
  el.textContent=msg; el.classList.add('show');
  clearTimeout(el._t); el._t=setTimeout(()=>el.classList.remove('show'),1400);
}

document.addEventListener('keydown',e=>{
  if(e.key===' '){ e.preventDefault(); show(mode==='svg'?'png':'svg'); }
  else if(e.key==='o'||e.key==='O'){ show('overlay'); }
  else if(e.key==='s'||e.key==='S'){ showPngInSvg(); flash('PNG revealed'); }
  else if(e.key==='h'||e.key==='H'){ hidePngInSvg(); flash('PNG hidden'); }
});
</script>
</body>
</html>
""";
            File.WriteAllText(comparePath, compareHtml);
            Console.Write(" compare✓");
        }
        catch (Exception cex) { Console.Write($" compare-err({cex.Message[..Math.Min(20,cex.Message.Length)]})"); }

        // ── Thumbnail (copy from thumbnails folder) ───────────────────────
        var thumbSrc = Path.Combine(ThumbnailDir, $"thumbnail_{boardId}.png");
        if (File.Exists(thumbSrc))
        {
            File.Copy(thumbSrc, Path.Combine(boardDir, "board-thumbnail.png"), overwrite: true);
            Console.Write(" thumb✓");
        }

        // ── Fluid ops consolidation ───────────────────────────────────────
        var fluidOpsPath = Path.Combine(boardDir, "board-fluid-ops.json");
        if (!File.Exists(fluidOpsPath))
        {
            try
            {
                var apiFiles2 = Directory.GetFiles(boardDir, "api-response-*.json")
                    .Concat(Directory.GetFiles(boardDir, "content-batch-*.json"))
                    .OrderBy(x => x).ToList();
                if (apiFiles2.Count > 0)
                {
                    var opsArr = new JsonArray();
                    foreach (var f2 in apiFiles2)
                    {
                        var raw = File.ReadAllText(f2);
                        var nl2 = raw.IndexOf('\n'); if (nl2 < 0) continue;
                        var url2 = raw[..nl2].Replace("// URL:", "").Trim();
                        var jsonStr = raw[(nl2+1)..].TrimStart();
                        if (!jsonStr.StartsWith('{') && !jsonStr.StartsWith('[')) continue;
                        var entry = new JsonObject {
                            ["url"]  = url2,
                            ["file"] = Path.GetFileName(f2),
                            ["data"] = JsonNode.Parse(jsonStr)
                        };
                        opsArr.Add(entry);
                    }
                    File.WriteAllText(fluidOpsPath, opsArr.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
                    Console.Write(" fluid✓");
                }
            }
            catch (Exception fex) { Console.Write($" fluid-err({fex.Message[..Math.Min(20,fex.Message.Length)]})"); }
        }

        // ── Board metadata JSON ───────────────────────────────────────────
        try
        {
            var wbInfo = WbSvgConverter.ExtractInfo(boardDir, boardId, ThumbnailDir);
            var filesNode = new JsonObject {
                ["svg"]        = File.Exists(Path.Combine(boardDir, "board-canvas.svg"))    ? (JsonNode?)"board-canvas.svg"    : null,
                ["screenshot"] = File.Exists(Path.Combine(boardDir, "board-screenshot.png"))? (JsonNode?)"board-screenshot.png": null,
                ["thumbnail"]  = File.Exists(Path.Combine(boardDir, "board-thumbnail.png")) ? (JsonNode?)"board-thumbnail.png" : null,
                ["fluidOps"]   = File.Exists(fluidOpsPath)                                   ? (JsonNode?)"board-fluid-ops.json": null
            };
            var elemTypesJson = JsonNode.Parse(
                System.Text.Json.JsonSerializer.Serialize(wbInfo.ElementTypes,
                    new JsonSerializerOptions { TypeInfoResolver = new System.Text.Json.Serialization.Metadata.DefaultJsonTypeInfoResolver() }));
            var metaNode = new JsonObject {
                ["boardId"]   = boardId,
                ["title"]     = wbInfo.Title,
                ["createdAt"] = wbInfo.Created  != default ? (JsonNode?)wbInfo.Created.ToString("O")  : null,
                ["modifiedAt"]= wbInfo.Modified != default ? (JsonNode?)wbInfo.Modified.ToString("O") : null,
                ["authorId"]  = wbInfo.AuthorId,
                ["tenantId"]  = wbInfo.TenantId,
                ["extraction"] = new JsonObject {
                    ["extractedAt"]      = DateTime.UtcNow.ToString("O"),
                    ["method"]           = "playwright-dom-svg",
                    ["inkGroupCount"]    = svgGroupCount,
                    ["totalPathCount"]   = svgPathCount,
                    ["viewBoxWidth"]     = (int)svgWidth,
                    ["viewBoxHeight"]    = (int)svgHeight,
                    ["elementTypes"]     = elemTypesJson,
                    ["totalApiElements"] = wbInfo.TotalElements,
                    ["opBatches"]        = wbInfo.TotalBatches,
                    ["inkGroups"]        = svgGroupsMeta != null ? JsonNode.Parse(svgGroupsMeta) : new JsonArray()
                },
                ["files"] = filesNode
            };
            File.WriteAllText(Path.Combine(boardDir, "board-metadata.json"),
                metaNode.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
            Console.Write(" meta✓");
        }
        catch (Exception mex) { Console.Write($" meta-err({mex.Message[..Math.Min(30,mex.Message.Length)]})"); }

        // ── If --both mode: also write the .whiteboard.svg ────────────────
        if (alsoSvg)
        {
            try
            {
                // Write the final .whiteboard.svg into the per-board archive folder.
                var svgPath = Path.Combine(boardDir, $"{boardId}.whiteboard.svg");
                // Prefer vector SVG from canvas interceptor; fall back to screenshot embed
                if (File.Exists(Path.Combine(boardDir, "board-canvas.svg")))
                {
                    // Wrap the vector SVG with metadata
                    var inner = File.ReadAllText(Path.Combine(boardDir, "board-canvas.svg"));
                    File.WriteAllText(svgPath, WbSvgConverter.WrapWithMetadata(inner, boardId, null), System.Text.Encoding.UTF8);
                }
                else
                {
                    var boardInfo = WbSvgConverter.ExtractInfo(boardDir, boardId, boardDir);
                    File.WriteAllText(svgPath, WbSvgConverter.BuildSvg(boardInfo), System.Text.Encoding.UTF8);
                }
                Console.Write($" → svg({new FileInfo(svgPath).Length / 1024}KB)✓");
            }
            catch (Exception svgEx) { Console.Write($" svg-err({svgEx.Message[..Math.Min(30,svgEx.Message.Length)]})"); }
        }
        Console.WriteLine();
        ok++;
    }
    catch (Exception ex)
    {
        Console.WriteLine($"FAILED: {ex.Message[..Math.Min(60, ex.Message.Length)]}");
        failed++;
    }

    await Task.Delay(300);
}

await ctx.CloseAsync();

Console.WriteLine();
Console.WriteLine($"Done: {ok} extracted  |  {skipped} skipped  |  {failed} failed");
Console.WriteLine();
Console.WriteLine("Next: dotnet run WhiteboardToSvg.cs -- --redo");

return 0;

// Look up a board's title from the cached board list JSON files.
static string? GetBoardTitle(string boardId, string boardsDir)
{
    var exportsDir = Path.GetDirectoryName(boardsDir)!;
    foreach (var f in Directory.GetFiles(exportsDir, "boards-list*.json"))
    {
        try
        {
            var j = System.Text.Json.JsonDocument.Parse(File.ReadAllText(f));
            if (j.RootElement.ValueKind != System.Text.Json.JsonValueKind.Array) continue;
            foreach (var item in j.RootElement.EnumerateArray())
            {
                if (item.TryGetProperty("id", out var idEl) && idEl.GetString() == boardId
                    && item.TryGetProperty("title", out var tEl) && tEl.ValueKind == System.Text.Json.JsonValueKind.String)
                {
                    var t = tEl.GetString();
                    if (!string.IsNullOrWhiteSpace(t)) return t;
                }
            }
        }
        catch { }
    }
    return null;
}

static int GetBoardPickerIndex(string boardId, string boardsDir)
{
    // Load board lists and sort by lastModifiedTime descending (same as the picker's sort order)
    var allBoards = new List<(string Id, DateTime Modified)>();
    var exportsDir = Path.GetDirectoryName(boardsDir)!;
    foreach (var f in Directory.GetFiles(exportsDir, "boards-list*.json"))
    {
        try
        {
            var j = System.Text.Json.JsonDocument.Parse(File.ReadAllText(f));
            if (j.RootElement.ValueKind != System.Text.Json.JsonValueKind.Array) continue;
            foreach (var item in j.RootElement.EnumerateArray())
            {
                var id = item.TryGetProperty("id", out var idEl) ? idEl.GetString() ?? "" : "";
                var modified = item.TryGetProperty("lastModifiedTime", out var modEl)
                    && DateTime.TryParse(modEl.GetString(), out var dt) ? dt : DateTime.MinValue;
                if (!string.IsNullOrEmpty(id))
                    allBoards.Add((id, modified));
            }
        }
        catch { }
    }
    if (allBoards.Count == 0) return -1;
    // Deduplicate, sort descending by lastModifiedTime
    var sorted = allBoards.GroupBy(b => b.Id).Select(g => g.OrderByDescending(b => b.Modified).First())
        .OrderByDescending(b => b.Modified).ToList();
    var idx = sorted.FindIndex(b => b.Id == boardId);
    return idx; // 0-based position in the picker
}

record ExtractResult(string Type, string? Content, double Width, double Height);

// Win32 helpers to force the Playwright browser window to foreground
static partial class Win32
{
    [System.Runtime.InteropServices.DllImport("user32.dll")] public static extern bool SetForegroundWindow(IntPtr h);
    [System.Runtime.InteropServices.DllImport("user32.dll")] public static extern bool ShowWindow(IntPtr h, int n);
}

// ── Inline SVG converter (mirrors WhiteboardToSvg.cs logic) ───────────────

static class WbSvgConverter
{
    public static WbInfo ExtractInfo(string boardDir, string boardId, string thumbsDir)
    {
        // Image priority: board-screenshot.png (real board), then thumbnail, then fallback
        string? ssB64 = null; int ssW = 1920, ssH = 1080;
        var imagePath =
            File.Exists(Path.Combine(boardDir, "board-screenshot.png")) ? Path.Combine(boardDir, "board-screenshot.png") :
            File.Exists(Path.Combine(thumbsDir, $"thumbnail_{boardId}.png")) ? Path.Combine(thumbsDir, $"thumbnail_{boardId}.png") :
            Path.Combine(boardDir, "screenshot.png");
        if (File.Exists(imagePath))
        {
            var b = File.ReadAllBytes(imagePath);
            ssB64 = Convert.ToBase64String(b);
            if (b.Length > 24 && b[1] == 'P' && b[2] == 'N' && b[3] == 'G')
            {
                ssW = (b[16]<<24)|(b[17]<<16)|(b[18]<<8)|b[19];
                ssH = (b[20]<<24)|(b[21]<<16)|(b[22]<<8)|b[23];
            }
        }

        string? title = null; DateTime created = default, modified = default;
        string? authorId = null, tenantId = null;
        int totalElements = 0, totalBatches = 0;
        var elementTypes = new Dictionary<string, int>();

        var apiFiles = Directory.GetFiles(boardDir, "api-response-*.json")
            .Concat(Directory.GetFiles(boardDir, "content-batch-*.json"))
            .OrderBy(f => f).ToList();

        foreach (var f in apiFiles)
        {
            try
            {
                var raw = File.ReadAllText(f);
                var nl  = raw.IndexOf('\n'); if (nl < 0) continue;
                var url = raw[..nl].Replace("// URL:", "").Trim();
                var json = raw[(nl+1)..].TrimStart();
                if (!json.StartsWith('{') && !json.StartsWith('[')) continue;
                var doc = JsonNode.Parse(json); if (doc == null) continue;

                if (url.Contains("/api/v1.0/whiteboards") && doc is JsonArray arr)
                    foreach (var item in arr)
                        if (item?["id"]?.ToString() == boardId)
                        {
                            title    = item["title"]?.ToString();
                            authorId = item["userId"]?.ToString();
                            tenantId = item["ownerTenantId"]?.ToString();
                            if (DateTime.TryParse(item["createdTime"]?.ToString(),     out var ct)) created  = ct;
                            if (DateTime.TryParse(item["lastModifiedTime"]?.ToString(), out var mt)) modified = mt;
                        }

                var gchs = doc?["gchs"] as JsonArray;
                if (gchs != null && gchs.Count > 0)
                {
                    totalBatches++;
                    if (authorId == null) { authorId = gchs[0]?["author"]?["id"]?.ToString(); tenantId = gchs[0]?["author"]?["tenant"]?.ToString(); }
                    foreach (var gch in gchs)
                    {
                        var b64 = (gch as JsonObject)?["gch"]?.ToString(); if (b64 == null) continue;
                        try { CountElements(b64, elementTypes); totalElements = elementTypes.Values.Sum(); } catch { }
                    }
                }
            }
            catch { }
        }

        return new WbInfo(boardId, title, created, modified, authorId, tenantId,
            totalElements, totalBatches, ssB64, ssW, ssH, elementTypes);
    }

    static void CountElements(string b64, Dictionary<string, int> counts)
    {
        var bytes = Convert.FromBase64String(b64); if (bytes.Length < 6) return;
        using var ms = new System.IO.MemoryStream(bytes, 4, bytes.Length - 4);
        using var gz = new System.IO.Compression.GZipStream(ms, System.IO.Compression.CompressionMode.Decompress);
        using var buf = new System.IO.MemoryStream(); gz.CopyTo(buf);
        var json = System.Text.Encoding.UTF8.GetString(buf.ToArray());
        var doc = JsonNode.Parse(json); if (doc?["groupTrees"] is not JsonArray trees) return;
        foreach (var tree in trees) WalkTree(tree as JsonObject, counts);
    }

    static void WalkTree(JsonObject? node, Dictionary<string, int> counts)
    {
        if (node == null) return;
        var t = node["nrefIsa"]?.ToString() switch
        {
            "b411b923-3baf-5d9b-afe1-3ae7cb671172" => "InkStroke",
            "c6187257-f333-5d68-ae73-72ae40df8518" => "StickyNote",
            "b97b9a09-0a67-56ab-ac0d-b8f3194f8be7" => "InkStrokeGroup",
            _ => null
        };
        if (t != null) counts[t] = (counts.TryGetValue(t, out var n) ? n : 0) + 1;
        if (node["traits"] is JsonArray traits)
            foreach (var trait in traits)
                if (trait?["children"] is JsonArray ch)
                    foreach (var c in ch) WalkTree(c as JsonObject, counts);
    }

    public static string WrapWithMetadata(string innerSvg, string boardId, string? title)
    {
        // The board-canvas.svg from the canvas interceptor is already a complete SVG.
        // Inject wb: metadata attributes and a title bar group on top.
        var insert = $" wb:boardId=\"{E(boardId)}\" wb:source=\"microsoft-whiteboard\" wb:exportedAt=\"{DateTime.UtcNow:O}\"";
        var result = innerSvg.Replace("<svg ", $"<svg xmlns:wb=\"https://magicsuite.net/whiteboard/1.0\" xmlns:dc=\"http://purl.org/dc/elements/1.1/\"{insert} ", StringComparison.OrdinalIgnoreCase);
        // Add dc metadata block after opening <svg...>
        var metaBlock = $"\n  <metadata><dc:identifier>{E(boardId)}</dc:identifier><dc:source>Microsoft Whiteboard (canvas vector)</dc:source></metadata>";
        var insertPos = result.IndexOf('>') + 1;
        if (insertPos > 0) result = result[..insertPos] + metaBlock + result[insertPos..];
        return result;
    }

    public static string BuildSvg(WbInfo b)
    {
        int w = b.W > 0 ? b.W : 1920, h = b.H > 0 ? b.H : 1080;
        var tc = b.ElementTypes;
        var sb = new System.Text.StringBuilder();
        sb.AppendLine("<?xml version=\"1.0\" encoding=\"UTF-8\"?>");
        sb.AppendLine($"<!-- .whiteboard.svg — Microsoft Whiteboard Export -->");
        sb.AppendLine($"<svg xmlns=\"http://www.w3.org/2000/svg\" xmlns:wb=\"https://magicsuite.net/whiteboard/1.0\"");
        sb.AppendLine($"     xmlns:dc=\"http://purl.org/dc/elements/1.1/\" xmlns:xlink=\"http://www.w3.org/1999/xlink\"");
        sb.AppendLine($"     width=\"{w}\" height=\"{h}\" viewBox=\"0 0 {w} {h}\"");
        sb.AppendLine($"     wb:boardId=\"{E(b.Id)}\" wb:source=\"microsoft-whiteboard\" wb:exportedAt=\"{DateTime.UtcNow:O}\">");
        sb.AppendLine("  <metadata>");
        sb.Append($"    <wb:board id=\"{E(b.Id)}\"");
        if (b.Title != null) sb.Append($" title=\"{E(b.Title)}\"");
        if (b.Created  != default) sb.Append($" createdAt=\"{b.Created:O}\"");
        if (b.Modified != default) sb.Append($" modifiedAt=\"{b.Modified:O}\"");
        sb.AppendLine($" elementCount=\"{b.TotalElements}\" opBatchCount=\"{b.TotalBatches}\"/>");
        sb.AppendLine($"    <dc:title>{E(b.Title ?? b.Id)}</dc:title>");
        sb.AppendLine($"    <dc:identifier>{E(b.Id)}</dc:identifier>");
        if (b.Created != default) sb.AppendLine($"    <dc:date>{b.Created:O}</dc:date>");
        sb.AppendLine($"    <dc:source>Microsoft Whiteboard</dc:source>");
        if (tc.Count > 0) { sb.AppendLine("    <wb:elements>"); foreach (var kv in tc) sb.AppendLine($"      <wb:elementType name=\"{E(kv.Key)}\" count=\"{kv.Value}\"/>"); sb.AppendLine("    </wb:elements>"); }
        sb.AppendLine("  </metadata>");
        sb.AppendLine($"  <rect width=\"{w}\" height=\"{h}\" fill=\"white\"/>");
        if (b.Screenshot != null)
        {
            sb.AppendLine($"  <image id=\"board\" x=\"0\" y=\"34\" width=\"{w}\" height=\"{h-34}\"");
            sb.AppendLine($"         preserveAspectRatio=\"xMidYMid meet\"");
            sb.AppendLine($"         xlink:href=\"data:image/png;base64,{b.Screenshot}\"/>");
        }
        sb.AppendLine("  <g id=\"titlebar\" opacity=\"0.9\">");
        sb.AppendLine($"    <rect x=\"0\" y=\"0\" width=\"{w}\" height=\"34\" fill=\"#1e1e2e\"/>");
        sb.AppendLine($"    <text x=\"12\" y=\"22\" font-family=\"Segoe UI,sans-serif\" font-size=\"14\" fill=\"white\">{E(b.Title ?? "(untitled)")}</text>");
        sb.AppendLine($"    <text x=\"{w-10}\" y=\"22\" text-anchor=\"end\" font-family=\"monospace\" font-size=\"10\" fill=\"#666\">{E(b.Id)}</text>");
        sb.AppendLine("  </g>");
        sb.AppendLine("</svg>");
        return sb.ToString();
    }

    static string E(string? s) => s == null ? "" :
        s.Replace("&","&amp;").Replace("<","&lt;").Replace(">","&gt;").Replace("\"","&quot;");
}

record WbInfo(string Id, string? Title, DateTime Created, DateTime Modified,
    string? AuthorId, string? TenantId, int TotalElements, int TotalBatches,
    string? Screenshot, int W, int H, Dictionary<string,int> ElementTypes);
