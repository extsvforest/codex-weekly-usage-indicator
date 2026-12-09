using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace WeeklyUsageIndicator;

/// <summary>
/// Headless JSON CLI and native transparent Win32 layered HUD sidecar bridge for Taerim Studio OS.
/// Strictly additive: standalone WeeklyUsageIndicator behavior is untouched unless a --taerim-* flag is passed.
/// </summary>
internal static class TaerimSidecar
{
    private static readonly JsonSerializerOptions JsonOut = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        WriteIndented = false
    };

    internal static bool TryHandle(string[] args, out int exitCode)
    {
        exitCode = 0;
        if (args.Length == 0) return false;
        var cmd = args[0];
        if (cmd.Equals("--taerim-accounts-json", StringComparison.OrdinalIgnoreCase))
        {
            exitCode = RunAccountsJson();
            return true;
        }
        if (cmd.Equals("--taerim-refresh-json", StringComparison.OrdinalIgnoreCase))
        {
            exitCode = RunRefreshJson(args[1..]);
            return true;
        }
        if (cmd.Equals("--taerim-switch-codex", StringComparison.OrdinalIgnoreCase))
        {
            exitCode = RunSwitchCodex(args[1..]);
            return true;
        }
        if (cmd.Equals("--taerim-sidecar", StringComparison.OrdinalIgnoreCase))
        {
            exitCode = RunHudSidecar();
            return true;
        }
        return false;
    }

    private static void WriteJsonStdout(object payload)
    {
        Console.OutputEncoding = new UTF8Encoding(false);
        Console.WriteLine(JsonSerializer.Serialize(payload, JsonOut));
        Console.Out.Flush();
    }

    private static int RunAccountsJson()
    {
        try
        {
            var payload = CollectAllAccountsSnapshot();
            WriteJsonStdout(payload);
            return 0;
        }
        catch (Exception ex)
        {
            WriteJsonStdout(new { ok = false, error = ex.Message });
            return 1;
        }
    }

    private static int RunRefreshJson(string[] rest)
    {
        string provider = "all";
        string? accountId = null;
        for (int i = 0; i < rest.Length; i++)
        {
            if (rest[i].Equals("--provider", StringComparison.OrdinalIgnoreCase) && i + 1 < rest.Length)
                provider = rest[++i].Trim().ToLowerInvariant();
            else if (rest[i].Equals("--account", StringComparison.OrdinalIgnoreCase) && i + 1 < rest.Length)
                accountId = rest[++i].Trim();
        }

        var errors = new List<string>();
        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(75));

            if (provider is "all" or "codex")
            {
                try
                {
                    RefreshCodexAsync(accountId, cts.Token).GetAwaiter().GetResult();
                }
                catch (Exception ex) { errors.Add($"codex: {ex.Message}"); }
            }

            if (provider is "all" or "claude")
            {
                try
                {
                    using var controller = new ClaudeAccountController();
                    if (!string.IsNullOrWhiteSpace(accountId))
                    {
                        _ = controller.ReadUsageAsync(accountId, cts.Token).GetAwaiter().GetResult();
                    }
                    else
                    {
                        var outcomes = controller.ReadUsageManyAsync(null, cts.Token).GetAwaiter().GetResult();
                        foreach (var o in outcomes)
                        {
                            if (o.Failure is not null) errors.Add($"claude({o.ProfileId}): {o.Failure.Message}");
                        }
                    }
                }
                catch (Exception ex) { errors.Add($"claude: {ex.Message}"); }
            }

            if (provider is "all" or "antigravity" or "agy")
            {
                try
                {
                    var agyStore = new AntigravityAccountStore();
                    using var reader = new AntigravityUsageReader(agyStore);
                    var res = reader.ReadAsync(cts.Token).GetAwaiter().GetResult();
                    if (res.Kind != AntigravityReadKind.Success && !string.IsNullOrWhiteSpace(res.Detail))
                        errors.Add($"antigravity: {res.Detail}");
                }
                catch (Exception ex) { errors.Add($"antigravity: {ex.Message}"); }
            }

            var payload = CollectAllAccountsSnapshot(errors.Count > 0 ? errors : null);
            WriteJsonStdout(payload);
            return 0;
        }
        catch (Exception ex)
        {
            WriteJsonStdout(new { ok = false, error = ex.Message, errors });
            return 1;
        }
    }

    private static async Task RefreshCodexAsync(string? accountId, CancellationToken token)
    {
        var store = new CodexAccountStore();
        var accounts = store.ListAccounts();
        var targets = string.IsNullOrWhiteSpace(accountId)
            ? accounts
            : accounts.Where(a => a.Id == accountId).ToArray();

        foreach (var account in targets)
        {
            if (account.IsActive)
            {
                using var client = new AppServerClient();
                var identity = store.GetCurrentIdentity().Key;
                var usage = await client.GetWeeklyUsageWithAccountAsync(token).ConfigureAwait(false);
                if (usage.IsChatGpt)
                {
                    store.SaveUsage(identity, usage.Usage);
                }
            }
            else
            {
                await CodexAccountUsageReader.ReadInactiveAsync(store, account.Id, token).ConfigureAwait(false);
            }
        }
    }

    private static int RunSwitchCodex(string[] rest)
    {
        var targetId = rest.FirstOrDefault(a => !a.StartsWith("--", StringComparison.Ordinal))?.Trim();
        if (string.IsNullOrWhiteSpace(targetId))
        {
            WriteJsonStdout(new { ok = false, error = "전환할 Codex 계정 ID가 필요합니다." });
            return 1;
        }
        try
        {
            var store = new CodexAccountStore();
            var accounts = store.ListAccounts();
            var target = accounts.SingleOrDefault(a => a.Id == targetId)
                ?? throw new InvalidOperationException("저장된 Codex 계정을 찾을 수 없습니다.");
            if (target.IsActive)
            {
                WriteJsonStdout(new { ok = true, activeId = target.Id, label = target.Label, message = $"이미 '{target.Label}' 계정이 활성 상태입니다." });
                return 0;
            }

            CodexAccountRuntime.AssertWritersStopped();
            CodexAccountRuntime.ClearStaleLoginDirectories(store.RootPath);

            var wslService = new WslCodexService(store.RootPath);
            var enabledKeys = new WslCodexConnections(store.RootPath).EnabledKeys();
            var enabledTargets = wslService.GetConnectedTargets()
                .Where(t => enabledKeys.Contains(t.Key))
                .ToArray();

            string suffix = "Windows";
            if (enabledTargets.Length > 0)
            {
                var coordinator = new WslCodexSwitchCoordinator(store.RootPath, wslService);
                using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(45));
                var currentId = accounts.FirstOrDefault(a => a.IsActive)?.Id
                    ?? throw new InvalidOperationException("현재 활성 Codex 계정이 등록되어 있지 않습니다.");
                _ = coordinator.SwitchAsync(
                    target.Id,
                    enabledTargets,
                    () => currentId,
                    id => store.SwitchTo(id, CodexAccountRuntime.AssertWritersStopped),
                    cts.Token).GetAwaiter().GetResult();
                suffix = $"Windows + WSL ({enabledTargets.Length})";
            }
            else
            {
                store.SwitchTo(target.Id, CodexAccountRuntime.AssertWritersStopped);
            }

            WriteJsonStdout(new
            {
                ok = true,
                activeId = target.Id,
                label = target.Label,
                message = $"Codex 계정을 '{target.Label}'(으)로 전환했습니다 ({suffix})."
            });
            return 0;
        }
        catch (Exception ex)
        {
            WriteJsonStdout(new { ok = false, error = ex.Message });
            return 1;
        }
    }

    private static object CollectAllAccountsSnapshot(List<string>? refreshErrors = null)
    {
        var now = DateTimeOffset.UtcNow;

        // 1. Codex
        var codexStore = new CodexAccountStore();
        IReadOnlyList<SavedCodexAccount> codexRaw = Array.Empty<SavedCodexAccount>();
        string? codexError = null;
        try { codexRaw = codexStore.ListAccounts(); }
        catch (Exception ex) { codexError = ex.Message; }

        var codexRows = codexRaw.Select(a =>
        {
            int? weeklyRem = a.Usage is { UsedPercent: >= 0 and <= 100 } u ? Math.Clamp(100 - u.UsedPercent, 0, 100) : null;
            int? shortRem = a.Usage?.ShortWindow is { UsedPercent: >= 0 and <= 100 } s ? Math.Clamp(100 - s.UsedPercent, 0, 100) : null;
            return new
            {
                id = a.Id,
                label = a.Label,
                hint = a.IdentityHint,
                isActive = a.IsActive,
                weeklyRemaining = weeklyRem,
                weeklyResetsAt = a.Usage?.ResetsAt?.ToString("O"),
                shortRemaining = shortRem,
                shortResetsAt = a.Usage?.ShortWindow?.ResetsAt?.ToString("O"),
                observedAt = a.ObservedAt?.ToString("O"),
            };
        }).ToArray();

        // 2. Claude (includes Fable remaining % + Weekly + FiveHour + ResetsAt!)
        var claudeStore = new ClaudeProfileStore();
        var claudeCache = ClaudeUsageFileCacheStore.CreateDefault();
        IReadOnlyList<ClaudeProfile> claudeRaw = Array.Empty<ClaudeProfile>();
        string? claudeError = null;
        try { claudeRaw = claudeStore.ListProfiles(); }
        catch (Exception ex) { claudeError = ex.Message; }

        var claudeRows = claudeRaw.Select(p =>
        {
            ClaudeUsageCacheEntry? entry = p.Identity is { } ident
                ? claudeCache.Last(p.Id + ":" + ident.Key)
                : null;
            var snap = entry?.Snapshot;
            int? weeklyRem = snap?.Weekly is { } w ? Math.Clamp((int)Math.Round(100d - w.UsedPercent), 0, 100) : null;
            int? fableRem = snap?.Fable is { } f ? Math.Clamp((int)Math.Round(100d - f.UsedPercent), 0, 100) : null;
            int? fiveHourRem = snap?.FiveHour is { } h ? Math.Clamp((int)Math.Round(100d - h.UsedPercent), 0, 100) : null;
            return new
            {
                id = p.Id,
                label = p.Label,
                hint = p.IdentityHint,
                subscriptionType = p.Identity?.SubscriptionType,
                isSelected = p.IsSelected,
                isDefault = p.IsDefault,
                isVerified = p.IsVerified,
                weeklyRemaining = weeklyRem,
                weeklyResetsAt = snap?.Weekly?.ResetsAt?.ToString("O"),
                fableRemaining = fableRem,
                fableResetsAt = snap?.Fable?.ResetsAt?.ToString("O"),
                fiveHourRemaining = fiveHourRem,
                fiveHourResetsAt = snap?.FiveHour?.ResetsAt?.ToString("O"),
                observedAt = entry?.LastUpdatedAt.ToString("O"),
            };
        }).ToArray();

        // 3. Antigravity
        var agyStore = new AntigravityAccountStore();
        IReadOnlyList<AntigravityAccount> agyRaw = Array.Empty<AntigravityAccount>();
        string? agyError = null;
        try { agyRaw = agyStore.ListAccounts(); }
        catch (Exception ex) { agyError = ex.Message; }

        var agyRows = agyRaw.Select(a => new
        {
            identityKey = a.IdentityKey,
            label = a.Label,
            hint = a.Hint,
            observedAt = a.ObservedAt?.ToString("O"),
            geminiWeeklyRemaining = a.Usage?.GeminiWeekly?.RemainingPercent,
            geminiWeeklyResetsAt = a.Usage?.GeminiWeekly?.ResetsAt?.ToString("O"),
            geminiFiveHourRemaining = a.Usage?.GeminiFiveHour?.RemainingPercent,
            geminiFiveHourResetsAt = a.Usage?.GeminiFiveHour?.ResetsAt?.ToString("O"),
            thirdPartyWeeklyRemaining = a.Usage?.ThirdPartyWeekly?.RemainingPercent,
            thirdPartyWeeklyResetsAt = a.Usage?.ThirdPartyWeekly?.ResetsAt?.ToString("O"),
            thirdPartyFiveHourRemaining = a.Usage?.ThirdPartyFiveHour?.RemainingPercent,
            thirdPartyFiveHourResetsAt = a.Usage?.ThirdPartyFiveHour?.ResetsAt?.ToString("O"),
        }).ToArray();

        return new
        {
            ok = true,
            generatedAt = now.ToString("O"),
            refreshErrors,
            codex = new
            {
                error = codexError,
                hasPendingRecovery = codexStore.HasPendingRecovery || codexStore.HasPendingEnvironmentSwitch,
                accounts = codexRows,
            },
            claude = new
            {
                error = claudeError,
                selectedProfileId = claudeStore.SelectedProfileId,
                accounts = claudeRows,
            },
            antigravity = new
            {
                error = agyError,
                accounts = agyRows,
            },
        };
    }

    private static int RunHudSidecar()
    {
        Console.OutputEncoding = new UTF8Encoding(false);
        Application.SetUnhandledExceptionMode(UnhandledExceptionMode.CatchException);
        Application.ThreadException += (_, e) =>
        {
            try
            {
                Console.WriteLine(JsonSerializer.Serialize(new { @event = "error", error = e.Exception.Message }));
                Console.Out.Flush();
            }
            catch { }
            Environment.Exit(1);
        };
        ApplicationConfiguration.Initialize();
        UiText.SetLanguage("ko");
        using var form = new TaerimHudForm();
        Application.Run(form);
        return 0;
    }
}

internal sealed record TaerimHudGauge(string Provider, int? Remaining, bool Stale = false, bool Loading = false);

internal sealed record TaerimHudRenderState(
    IReadOnlyList<TaerimHudGauge> Gauges,
    bool Compact,
    bool Hovered,
    WidgetGround Ground);

/// <summary>
/// Faithful 1~3 provider extension of WidgetFace.cs (Codex + Claude + Antigravity)
/// preserving exact 38px ring / 5.5px stroke / Pretendard outline embolden / 1-of-255 alpha KeepPointer craft.
/// </summary>
internal static class TaerimHudFace
{
    internal const int Height = 64;
    private const float Corner = 18f;
    private const float SheetCorner = 10f;
    private const float Ring = 38f, Stroke = 5.5f, RingToNumber = 10f, Between = 26f, CompactItem = 48f;
    private const float Em = 29f, UnitScale = 0.56f, DigitsToUnit = 2.5f, Embolden = 0.9f;

    private sealed record Palette(
        Color Surface, Color SurfaceHovered, Color Value, Color Unit, Color Missing, Color Track,
        Color Codex, Color Claude, Color Antigravity);

    private static readonly Palette Floating = new(
        Surface: Color.FromArgb(27, 27, 28), SurfaceHovered: Color.FromArgb(37, 37, 38),
        Value: Color.FromArgb(245, 245, 247), Unit: Color.FromArgb(150, 245, 245, 247), Missing: Color.FromArgb(110, 245, 245, 247),
        Track: Color.FromArgb(28, 255, 255, 255),
        Codex: Color.FromArgb(124, 156, 255), Claude: Color.FromArgb(217, 119, 87), Antigravity: Color.FromArgb(53, 184, 162));

    private static readonly Palette OnDarkTaskbar = Floating with
    {
        Surface = Color.Transparent, SurfaceHovered = Color.FromArgb(20, 255, 255, 255),
        Unit = Color.FromArgb(160, 245, 245, 247), Track = Color.FromArgb(44, 255, 255, 255)
    };

    private static readonly Palette OnLightTaskbar = new(
        Surface: Color.Transparent, SurfaceHovered: Color.FromArgb(16, 0, 0, 0),
        Value: Color.FromArgb(28, 28, 30), Unit: Color.FromArgb(150, 28, 28, 30), Missing: Color.FromArgb(110, 28, 28, 30),
        Track: Color.FromArgb(34, 0, 0, 0),
        Codex: Color.FromArgb(78, 112, 224), Claude: Color.FromArgb(201, 98, 66), Antigravity: Color.FromArgb(29, 138, 120));

    internal static int DesignWidth(int count, bool compact)
    {
        count = Math.Clamp(count, 1, 3);
        if (compact) return count == 1 ? 64 : count == 2 ? 112 : 160;
        return count == 1 ? 144 : count == 2 ? 272 : 400;
    }

    internal static Size SizeAt(int count, bool compact, int scale)
    {
        scale = Math.Clamp(scale, 50, 200);
        var w = DesignWidth(count, compact);
        return new Size((w * scale + 99) / 100, (Height * scale + 99) / 100);
    }

    internal static Bitmap Render(TaerimHudRenderState state, int scale)
    {
        scale = Math.Clamp(scale, 50, 200);
        var count = Math.Clamp(state.Gauges.Count, 1, 3);
        var designW = DesignWidth(count, state.Compact);
        var size = SizeAt(count, state.Compact, scale);
        var bitmap = new Bitmap(size.Width, size.Height, PixelFormat.Format32bppPArgb);
        try
        {
            using var g = Graphics.FromImage(bitmap);
            g.Clear(Color.Transparent);

            var whole = g.Save();
            if (scale != 100)
            {
                var factor = scale / 100f;
                g.TranslateTransform((size.Width - designW * factor) / 2f, (size.Height - Height * factor) / 2f);
                g.ScaleTransform(factor, factor);
            }

            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.PixelOffsetMode = PixelOffsetMode.HighQuality;
            g.CompositingQuality = CompositingQuality.HighQuality;

            var palette = state.Ground switch
            {
                WidgetGround.DarkTaskbar => OnDarkTaskbar,
                WidgetGround.LightTaskbar => OnLightTaskbar,
                _ => Floating
            };

            var sheetRect = new RectangleF(0, 6, designW, Height - 12);
            DrawGround(g, state, palette, designW, sheetRect);

            var family = AccountFonts.Family();
            var capped = state.Gauges.Take(3).ToList();
            if (state.Compact)
            {
                var total = capped.Count * CompactItem;
                var x = (float)Math.Round((designW - total) / 2f);
                foreach (var gauge in capped)
                {
                    var accent = AccentFor(palette, gauge.Provider);
                    DrawRing(g, palette, gauge, accent, x + CompactItem / 2f, Height / 2f);
                    x += CompactItem;
                }
            }
            else
            {
                var rooms = capped.Select(item => NumberRoom(family, item)).ToArray();
                var total = rooms.Sum(r => Ring + RingToNumber + r) + Between * Math.Max(0, capped.Count - 1);
                var x = (float)Math.Round((designW - total) / 2f);
                var baseline = Baseline(family);
                for (var i = 0; i < capped.Count; i++)
                {
                    var gauge = capped[i];
                    var accent = AccentFor(palette, gauge.Provider);
                    DrawRing(g, palette, gauge, accent, x + Ring / 2f, Height / 2f);
                    DrawNumber(g, palette, family, gauge, x + Ring + RingToNumber, baseline);
                    x += Ring + RingToNumber + rooms[i] + Between;
                }
            }

            g.Restore(whole);
            if (state.Ground != WidgetGround.Floating) KeepPointer(bitmap, designW, sheetRect, scale);
            return bitmap;
        }
        catch
        {
            bitmap.Dispose();
            throw;
        }
    }

    private static Color AccentFor(Palette p, string provider) => provider switch
    {
        "claude" => p.Claude,
        "antigravity" or "agy" => p.Antigravity,
        _ => p.Codex
    };

    private static void DrawGround(Graphics g, TaerimHudRenderState state, Palette palette, int designW, RectangleF sheetRect)
    {
        if (state.Ground == WidgetGround.Floating)
        {
            using var body = WidgetFace.Rounded(new RectangleF(0, 0, designW, Height), Corner);
            using (var fill = new SolidBrush(state.Hovered ? palette.SurfaceHovered : palette.Surface)) g.FillPath(fill, body);
            var saved = g.Save();
            g.SetClip(body, CombineMode.Intersect);
            using var shade = WidgetFace.Rounded(new RectangleF(0.5f, 0.5f, designW - 1, Height + 6), Corner);
            using var shadePen = new Pen(Color.FromArgb(120, 0, 0, 0), 1.6f);
            g.DrawPath(shadePen, shade);
            using var light = WidgetFace.Rounded(new RectangleF(0.5f, -6.5f, designW - 1, Height + 6), Corner);
            using var lightPen = new Pen(Color.FromArgb(26, 255, 255, 255), 1f);
            g.DrawPath(lightPen, light);
            g.Restore(saved);
            return;
        }
        if (!state.Hovered) return;
        using var sheet = WidgetFace.Rounded(sheetRect, SheetCorner);
        using (var fill = new SolidBrush(palette.SurfaceHovered)) g.FillPath(fill, sheet);
        var clip = g.Save();
        g.SetClip(sheet, CombineMode.Intersect);
        using var lit = WidgetFace.Rounded(new RectangleF(sheetRect.Left + 0.5f, sheetRect.Top + 0.5f, sheetRect.Width - 1, sheetRect.Height + 6), SheetCorner);
        using var litPen = new Pen(state.Ground == WidgetGround.DarkTaskbar ? Color.FromArgb(30, 255, 255, 255) : Color.FromArgb(120, 255, 255, 255), 1f);
        g.DrawPath(litPen, lit);
        g.Restore(clip);
    }

    private static void KeepPointer(Bitmap face, int designW, RectangleF sheetRect, int scale)
    {
        var bounds = new Rectangle(Point.Empty, face.Size);
        var bits = face.LockBits(bounds, ImageLockMode.ReadWrite, PixelFormat.Format32bppPArgb);
        try
        {
            var pixels = new int[face.Width * face.Height];
            Marshal.Copy(bits.Scan0, pixels, 0, pixels.Length);
            var factor = scale / 100f;
            var offsetX = (face.Width - designW * factor) / 2f;
            var offsetY = (face.Height - Height * factor) / 2f;
            var left = (int)Math.Floor(offsetX + sheetRect.Left * factor);
            var right = (int)Math.Ceiling(offsetX + sheetRect.Right * factor);
            var top = (int)Math.Floor(offsetY + sheetRect.Top * factor);
            var bottom = (int)Math.Ceiling(offsetY + sheetRect.Bottom * factor);
            for (var y = Math.Max(0, top); y < Math.Min(face.Height, bottom); y++)
            {
                var rowStart = y * face.Width;
                for (var x = Math.Max(0, left); x < Math.Min(face.Width, right); x++)
                {
                    var idx = rowStart + x;
                    if (((uint)pixels[idx] >> 24) == 0) pixels[idx] = 0x01000000;
                }
            }
            Marshal.Copy(pixels, 0, bits.Scan0, pixels.Length);
        }
        finally { face.UnlockBits(bits); }
    }

    private static void DrawRing(Graphics g, Palette p, TaerimHudGauge gauge, Color accent, float cx, float cy)
    {
        var arc = new RectangleF(cx - Ring / 2f + Stroke / 2f, cy - Ring / 2f + Stroke / 2f, Ring - Stroke, Ring - Stroke);
        using (var track = new Pen(gauge.Remaining is null ? Fade(p.Track, 0.66f) : p.Track, Stroke)) g.DrawEllipse(track, arc);
        if (gauge.Remaining is not > 0) return;
        using var pen = new Pen(gauge.Stale ? Fade(accent, 0.5f) : accent, Stroke) { StartCap = LineCap.Round, EndCap = LineCap.Round };
        var sweep = 360f * Math.Min(100, gauge.Remaining.Value) / 100f;
        if (sweep >= 359.5f) g.DrawEllipse(pen, arc);
        else g.DrawArc(pen, arc, -90f, Math.Max(1f, sweep));
    }

    private static void DrawNumber(Graphics g, Palette p, FontFamily family, TaerimHudGauge gauge, float left, float baseline)
    {
        if (gauge.Remaining is not { } remaining)
        {
            using var mark = Outline(gauge.Loading ? "…" : "—", family, Em * 0.9f, baseline);
            MoveInkTo(mark, left);
            using var missing = new SolidBrush(p.Missing);
            g.FillPath(missing, mark);
            return;
        }
        using var digits = Outline(remaining.ToString(), family, Em, baseline);
        using var unit = Outline("%", family, Em * UnitScale, baseline);
        MoveInkTo(digits, left);
        MoveInkTo(unit, left + digits.GetBounds().Width + DigitsToUnit);
        var val = gauge.Stale ? Fade(p.Value, 0.55f) : p.Value;
        var quiet = gauge.Stale ? Fade(p.Unit, 0.7f) : p.Unit;
        using var vb = new SolidBrush(val); using var ub = new SolidBrush(quiet);
        using var vp = new Pen(val, Embolden) { LineJoin = LineJoin.Round };
        using var up = new Pen(quiet, Embolden * 0.6f) { LineJoin = LineJoin.Round };
        g.FillPath(vb, digits); g.DrawPath(vp, digits);
        g.FillPath(ub, unit); g.DrawPath(up, unit);
    }

    private static float NumberRoom(FontFamily family, TaerimHudGauge gauge)
    {
        if (gauge.Remaining is not { } remaining)
        {
            using var mark = Outline(gauge.Loading ? "…" : "—", family, Em * 0.9f, 0);
            return mark.GetBounds().Width;
        }
        using var digits = Outline(new string('0', remaining.ToString().Length), family, Em, 0);
        using var unit = Outline("%", family, Em * UnitScale, 0);
        return digits.GetBounds().Width + DigitsToUnit + unit.GetBounds().Width;
    }

    private static float Baseline(FontFamily family)
    {
        using var digit = Outline("0", family, Em, 0);
        var ink = digit.GetBounds();
        return Height / 2f - (ink.Top + ink.Bottom) / 2f;
    }

    private static GraphicsPath Outline(string text, FontFamily family, float em, float baseline)
    {
        var path = new GraphicsPath();
        using var format = (StringFormat)StringFormat.GenericTypographic.Clone();
        format.FormatFlags |= StringFormatFlags.NoWrap | StringFormatFlags.NoClip;
        var ascent = family.GetCellAscent(FontStyle.Regular) * em / family.GetEmHeight(FontStyle.Regular);
        path.AddString(text, family, (int)FontStyle.Regular, em, new PointF(0, baseline - ascent), format);
        return path;
    }

    private static void MoveInkTo(GraphicsPath path, float left)
    {
        using var shift = new Matrix();
        shift.Translate(left - path.GetBounds().Left, 0);
        path.Transform(shift);
    }

    private static Color Fade(Color c, float share) => Color.FromArgb((int)Math.Round(c.A * share), c);
}

internal sealed class TaerimHudForm : Form
{
    private readonly System.Windows.Forms.Timer _watchTimer = new() { Interval = 1000 };
    private readonly UsageToolTip _toolTip = new() { InitialDelay = 300 };
    private readonly ContextMenuStrip _menu = new();
    private List<TaerimHudGauge> _gauges = [new("codex", null), new("claude", null)];
    private int _scale = 75;
    private bool _compact;
    private string _groundMode = "auto";
    private bool _keepOnTop = true;
    private bool _hideFullscreen = true;
    private bool _wantVisible = true;
    private bool _isHovered;
    private bool _isDragging;
    private bool _movedDuringDrag;
    private Point _dragCursorStart;
    private Point _dragFormStart;
    private string _tooltipText = "태림 스튜디오 계정 사용량\n클릭하여 계정 관리 열기";

    protected override bool ShowWithoutActivation => true;

    protected override CreateParams CreateParams
    {
        get
        {
            var cp = base.CreateParams;
            cp.ExStyle |= 0x00000080 | 0x08000000 | 0x00080000; // TOOLWINDOW | NOACTIVATE | LAYERED
            if (_keepOnTop) cp.ExStyle |= 0x00000008; // TOPMOST
            return cp;
        }
    }

    public TaerimHudForm()
    {
        FormBorderStyle = FormBorderStyle.None;
        ShowInTaskbar = false;
        StartPosition = FormStartPosition.Manual;
        Text = "태림 스튜디오 사용량 인디케이터";
        Size = TaerimHudFace.SizeAt(_gauges.Count, _compact, _scale);
        PlaceDefaultOnTaskbar();

        var openItem = new ToolStripMenuItem("계정 관리 열기…");
        openItem.Click += (_, _) => EmitEvent("openAccounts");
        var refreshItem = new ToolStripMenuItem("사용량 새로고침");
        refreshItem.Click += (_, _) => EmitEvent("refreshNow");
        var resetItem = new ToolStripMenuItem("작업표시줄 기본 위치로 이동");
        resetItem.Click += (_, _) => { PlaceDefaultOnTaskbar(); PresentFace(); EmitPosition(); };
        _menu.Items.AddRange([openItem, refreshItem, new ToolStripSeparator(), resetItem]);
        ContextMenuStrip = _menu;

        MouseEnter += (_, _) => { _isHovered = true; PresentFace(); };
        MouseLeave += (_, _) => { _isHovered = false; PresentFace(); };
        MouseDown += (_, e) =>
        {
            if (e.Button != MouseButtons.Left) return;
            _isDragging = true;
            _movedDuringDrag = false;
            _dragCursorStart = Cursor.Position;
            _dragFormStart = Location;
        };
        MouseMove += (_, _) =>
        {
            if (!_isDragging) return;
            var cur = Cursor.Position;
            var dx = cur.X - _dragCursorStart.X;
            var dy = cur.Y - _dragCursorStart.Y;
            if (Math.Abs(dx) > 3 || Math.Abs(dy) > 3) _movedDuringDrag = true;
            Location = new Point(_dragFormStart.X + dx, _dragFormStart.Y + dy);
            PresentFace();
        };
        MouseUp += (_, e) =>
        {
            if (e.Button != MouseButtons.Left || !_isDragging) return;
            _isDragging = false;
            if (_movedDuringDrag)
            {
                SettleIntoTaskbar();
                PresentFace();
                EmitPosition();
            }
            else
            {
                EmitEvent("openAccounts");
            }
        };

        _watchTimer.Tick += (_, _) => TickWatch();
        _toolTip.TrackHover(this);
        Shown += (_, _) =>
        {
            _toolTip.SetHoverText(_tooltipText);
            PresentFace();
            _watchTimer.Start();
            EmitEvent("ready");
            StartStdinLoop();
        };
        FormClosing += (_, _) =>
        {
            _watchTimer.Stop();
            _toolTip.Dispose();
            _menu.Dispose();
        };
    }

    private void PlaceDefaultOnTaskbar()
    {
        var primary = Screen.PrimaryScreen?.Bounds ?? new Rectangle(0, 0, 1920, 1080);
        var tb = NativeWindow.Taskbars().FirstOrDefault(r => r.IntersectsWith(primary));
        if (!tb.IsEmpty && tb.Height >= 32)
        {
            var x = Math.Max(tb.Left + 16, tb.Right - Width - 260);
            var y = tb.Top + (tb.Height - Height) / 2;
            Location = new Point(x, y);
        }
        else
        {
            Location = new Point(primary.Right - Width - 24, primary.Bottom - Height - 72);
        }
    }

    private void SettleIntoTaskbar()
    {
        var center = new Point(Left + Width / 2, Top + Height / 2);
        foreach (var tb in NativeWindow.Taskbars())
        {
            if (tb.Contains(center))
            {
                var x = Math.Clamp(Left, tb.Left + 4, Math.Max(tb.Left + 4, tb.Right - Width - 4));
                var y = tb.Top + (tb.Height - Height) / 2;
                Location = new Point(x, y);
                return;
            }
        }
    }

    private WidgetGround ResolveGround()
    {
        if (_groundMode == "capsule") return WidgetGround.Floating;
        if (_groundMode == "transparent")
        {
            var detected = WidgetGrounds.At(Bounds);
            return detected == WidgetGround.LightTaskbar ? WidgetGround.LightTaskbar : WidgetGround.DarkTaskbar;
        }
        return WidgetGrounds.At(Bounds);
    }

    private sealed record HudUpdatePatch(
        bool? Visible,
        int? Scale,
        bool? Compact,
        string? GroundMode,
        bool? KeepOnTop,
        bool? HideFullscreen,
        bool ResetPosition,
        int? X,
        int? Y,
        string? Tooltip,
        List<TaerimHudGauge>? Gauges);

    private string? _lastRenderKey;

    private static Point ClampPointToMonitor(Point pt, Size sz)
    {
        var bounds = Screen.FromPoint(pt).Bounds;
        var minX = bounds.Left;
        var maxX = Math.Max(bounds.Left, bounds.Right - sz.Width);
        var minY = bounds.Top;
        var maxY = Math.Max(bounds.Top, bounds.Bottom - sz.Height);
        return new Point(Math.Clamp(pt.X, minX, maxX), Math.Clamp(pt.Y, minY, maxY));
    }

    private void PresentFace(bool force = true)
    {
        if (!IsHandleCreated || IsDisposed) return;
        var targetSize = TaerimHudFace.SizeAt(_gauges.Count, _compact, _scale);
        if (Size != targetSize)
        {
            var centerY = Top + Height / 2;
            var rightX = Right;
            Size = targetSize;
            Location = ClampPointToMonitor(new Point(rightX - Width, centerY - Height / 2), targetSize);
            force = true;
        }
        var ground = ResolveGround();
        var key = $"{_scale}|{_compact}|{_isHovered}|{ground}|{string.Join(",", _gauges.Select(g => $"{g.Provider}:{g.Remaining}:{g.Stale}:{g.Loading}"))}";
        if (!force && key == _lastRenderKey) return;
        _lastRenderKey = key;
        using var bmp = TaerimHudFace.Render(new TaerimHudRenderState(_gauges, _compact, _isHovered, ground), _scale);
        _ = NativeWindow.SetLayeredPicture(Handle, bmp);
    }

    private void TickWatch()
    {
        if (!IsHandleCreated || IsDisposed) return;
        var shouldShow = _wantVisible && !(_hideFullscreen && NativeWindow.IsForegroundWindowFullscreen(Handle));
        if (Visible != shouldShow) Visible = shouldShow;
        if (shouldShow)
        {
            if (_keepOnTop) _ = NativeWindow.TrySetTopMost(Handle, true);
            PresentFace(force: false);
        }
    }

    private void StartStdinLoop()
    {
        _ = Task.Run(async () =>
        {
            try
            {
                using var reader = new StreamReader(Console.OpenStandardInput(), new UTF8Encoding(false));
                while (true)
                {
                    var line = await reader.ReadLineAsync().ConfigureAwait(false);
                    if (line is null) break;
                    if (string.IsNullOrWhiteSpace(line)) continue;
                    ApplyCommandLine(line);
                }
            }
            catch { }
            finally
            {
                try
                {
                    if (!IsDisposed && IsHandleCreated)
                    {
                        BeginInvoke((Action)Close);
                    }
                    else
                    {
                        Environment.Exit(0);
                    }
                }
                catch
                {
                    Environment.Exit(0);
                }
            }
        });
    }

    private void ApplyCommandLine(string line)
    {
        try
        {
            using var doc = JsonDocument.Parse(line);
            var root = doc.RootElement;
            if (!root.TryGetProperty("cmd", out var cmdEl) || cmdEl.ValueKind != JsonValueKind.String) return;
            var cmd = cmdEl.GetString();
            if (cmd == "quit")
            {
                if (!IsDisposed && IsHandleCreated) BeginInvoke((Action)Close);
                else Environment.Exit(0);
                return;
            }
            if (cmd != "update") return;

            // P1-9: Parse ONLY nullable patch fields on the background thread; ALL merging & UI state mutation happen strictly on the UI thread!
            bool? visible = root.TryGetProperty("visible", out var vEl) && (vEl.ValueKind == JsonValueKind.True || vEl.ValueKind == JsonValueKind.False)
                ? vEl.GetBoolean()
                : null;
            int? scale = root.TryGetProperty("scale", out var sEl) && sEl.TryGetInt32(out var sv)
                ? Math.Clamp(sv, 50, 200)
                : null;
            bool? compact = root.TryGetProperty("compact", out var cEl) && (cEl.ValueKind == JsonValueKind.True || cEl.ValueKind == JsonValueKind.False)
                ? cEl.GetBoolean()
                : null;
            string? ground = root.TryGetProperty("groundMode", out var gEl) && gEl.ValueKind == JsonValueKind.String
                ? gEl.GetString()
                : null;
            bool? keepOnTop = root.TryGetProperty("keepOnTop", out var tEl) && (tEl.ValueKind == JsonValueKind.True || tEl.ValueKind == JsonValueKind.False)
                ? tEl.GetBoolean()
                : null;
            bool? hideFull = root.TryGetProperty("hideFullscreen", out var hfEl) && (hfEl.ValueKind == JsonValueKind.True || hfEl.ValueKind == JsonValueKind.False)
                ? hfEl.GetBoolean()
                : null;
            var resetPos = root.TryGetProperty("resetPosition", out var rpEl) && rpEl.ValueKind == JsonValueKind.True;
            int? posX = root.TryGetProperty("x", out var xEl) && xEl.TryGetInt32(out var xv) ? xv : null;
            int? posY = root.TryGetProperty("y", out var yEl) && yEl.TryGetInt32(out var yv) ? yv : null;
            var tip = root.TryGetProperty("tooltip", out var tipEl) && tipEl.ValueKind == JsonValueKind.String
                ? tipEl.GetString()
                : null;

            List<TaerimHudGauge>? gauges = null;
            if (root.TryGetProperty("gauges", out var arr) && arr.ValueKind == JsonValueKind.Array)
            {
                gauges = new List<TaerimHudGauge>();
                foreach (var item in arr.EnumerateArray())
                {
                    if (gauges.Count >= 3) break;
                    if (item.ValueKind != JsonValueKind.Object) continue;
                    var prov = item.TryGetProperty("provider", out var pEl) && pEl.ValueKind == JsonValueKind.String
                        ? (pEl.GetString() ?? "codex")
                        : "codex";
                    int? rem = item.TryGetProperty("remaining", out var rEl) && rEl.ValueKind == JsonValueKind.Number && rEl.TryGetInt32(out var rv)
                        ? Math.Clamp(rv, 0, 100)
                        : null;
                    var stale = item.TryGetProperty("stale", out var stEl) && stEl.ValueKind == JsonValueKind.True;
                    var loading = item.TryGetProperty("loading", out var ldEl) && ldEl.ValueKind == JsonValueKind.True;
                    gauges.Add(new TaerimHudGauge(prov, rem, stale, loading));
                }
                if (gauges.Count == 0) gauges.Add(new TaerimHudGauge("codex", null));
            }

            var patch = new HudUpdatePatch(visible, scale, compact, ground, keepOnTop, hideFull, resetPos, posX, posY, tip, gauges);
            if (!IsDisposed && IsHandleCreated)
            {
                BeginInvoke((Action)(() =>
                {
                    if (patch.Visible.HasValue) _wantVisible = patch.Visible.Value;
                    if (patch.Scale.HasValue) _scale = patch.Scale.Value;
                    if (patch.Compact.HasValue) _compact = patch.Compact.Value;
                    if (!string.IsNullOrWhiteSpace(patch.GroundMode)) _groundMode = patch.GroundMode!;
                    if (patch.KeepOnTop.HasValue) _keepOnTop = patch.KeepOnTop.Value;
                    if (patch.HideFullscreen.HasValue) _hideFullscreen = patch.HideFullscreen.Value;
                    if (patch.Gauges is not null) _gauges = patch.Gauges;
                    if (!string.IsNullOrWhiteSpace(patch.Tooltip))
                    {
                        _tooltipText = patch.Tooltip!;
                        _toolTip.SetHoverText(_tooltipText);
                    }
                    var nextSize = TaerimHudFace.SizeAt(_gauges.Count, _compact, _scale);
                    if (patch.ResetPosition) PlaceDefaultOnTaskbar();
                    else if (patch.X.HasValue && patch.Y.HasValue)
                    {
                        Location = ClampPointToMonitor(new Point(patch.X.Value, patch.Y.Value), nextSize);
                    }
                    Visible = _wantVisible;
                    if (Visible)
                    {
                        _ = NativeWindow.TrySetTopMost(Handle, _keepOnTop);
                        PresentFace(force: true);
                    }
                }));
            }
        }
        catch { }
    }

    private static void EmitEvent(string name)
    {
        try
        {
            Console.WriteLine(JsonSerializer.Serialize(new { @event = name }));
            Console.Out.Flush();
        }
        catch { }
    }

    private void EmitPosition()
    {
        try
        {
            Console.WriteLine(JsonSerializer.Serialize(new { @event = "positionChanged", x = Left, y = Top }));
            Console.Out.Flush();
        }
        catch { }
    }
}
