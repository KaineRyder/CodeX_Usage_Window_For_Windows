using System.Diagnostics;
using System.Globalization;
using System.Text.RegularExpressions;
using CodeXUsageFloat.Models;

namespace CodeXUsageFloat.Services;

public sealed class CodexCliUsageProvider : IUsageProvider
{
    private static readonly CodexCliCommand CliCommand = CodexCliCommand.Shared;
    private readonly CodexAppServerClient _appServerClient = new();

    public async Task<LoginStatus> GetLoginStatusAsync(CancellationToken cancellationToken = default)
    {
        bool cliAvailable;
        try
        {
            cliAvailable = await IsCliAvailableAsync(cancellationToken);
        }
        catch
        {
            cliAvailable = false;
        }

        if (!cliAvailable)
        {
            return new LoginStatus(false, "none", string.Empty, "未找到 codex 命令，请先安装 Codex CLI。");
        }

        var result = await RunAsync(["login", "status"], TimeSpan.FromSeconds(8), cancellationToken);
        var combined = CleanAnsi($"{result.StdOut}\n{result.StdErr}");
        if (result.ExitCode != 0)
        {
            return new LoginStatus(false, "none", string.Empty, "尚未登录 Codex，请点击登录。");
        }

        var account = Regex.Match(combined, @"(?im)(?:account|email|user)\s*[:：]\s*(?<value>[^\r\n]+)").Groups["value"].Value.Trim();
        var method = combined.Contains("api", StringComparison.OrdinalIgnoreCase) ? "API Key" : "ChatGPT";
        return new LoginStatus(true, method, account, null);
    }

    public async Task<UsageSnapshot> GetSnapshotAsync(CancellationToken cancellationToken = default)
    {
        var login = await GetLoginStatusAsync(cancellationToken);
        if (!login.IsLoggedIn)
        {
            return UsageSnapshot.Empty(login.Warning ?? "未登录");
        }

        string? appServerWarning = null;
        try
        {
            AppServerAccountResult? account = null;
            try
            {
                // Read the float's private Codex session. Do not force a token
                // refresh on every timer tick; the app-server and VS Code must
                // never compete over a shared credential store.
                account = await _appServerClient.ReadAccountAsync(cancellationToken, refreshToken: false);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch
            {
                // Older app-server builds may not expose account/read yet.
            }

            var usage = await _appServerClient.ReadUsageAsync(cancellationToken);

            var accountName = account?.DisplayName ?? account?.Email ?? login.AccountName;
            var snapshot = new UsageSnapshot(
                string.IsNullOrWhiteSpace(login.AccountName) ? "已登录账户" : login.AccountName,
                string.Empty,
                usage.Plan,
                usage.ModelName,
                usage.RemainingPercent,
                usage.AvailableResetCount,
                usage.NextResetAt,
                usage.CreditsRemaining,
                DateTimeOffset.Now,
                UsageSource.AppServer,
                null);
            return snapshot with
            {
                AccountName = string.IsNullOrWhiteSpace(accountName) ? snapshot.AccountName : accountName,
                AccountEmail = account?.Email ?? snapshot.AccountEmail,
                Plan = usage.Plan == PlanTier.Unknown ? account?.Plan ?? snapshot.Plan : usage.Plan,
                FiveHourWindow = usage.FiveHourWindow,
                WeeklyWindow = usage.WeeklyWindow,
            };
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception exception)
        {
            appServerWarning = exception.Message;
        }

        var output = await TryReadInteractiveStatusAsync(cancellationToken);
        var parser = new CodexOutputParser();
        var parsed = parser.Parse(output);
        if (parsed.RemainingPercent is null && parsed.CreditsRemaining is null && parsed.AvailableResetCount is null)
        {
            return new UsageSnapshot(
                string.IsNullOrWhiteSpace(login.AccountName) ? "已登录账户" : login.AccountName,
                string.Empty,
                PlanTier.Unknown,
                "Codex",
                null,
                null,
                null,
                null,
                DateTimeOffset.Now,
                UsageSource.None,
                string.IsNullOrWhiteSpace(appServerWarning)
                    ? "已登录，但额度接口没有返回可解析字段。请打开官方用量面板查看额度。"
                    : $"已登录，但额度同步失败：{appServerWarning}。请重新刷新或打开官方用量面板查看额度。");
        }

        return parsed with
        {
            AccountName = string.IsNullOrWhiteSpace(login.AccountName) ? parsed.AccountName : login.AccountName,
            Source = UsageSource.Cli,
            Warning = parsed.Warning ?? appServerWarning,
        };
    }

    public void Dispose() => _appServerClient.Dispose();

    public async Task LogoutAsync(CancellationToken cancellationToken = default)
    {
        try
        {
            // This is the documented app-server logout endpoint and clears the
            // Codex-managed ChatGPT/API-key session without touching app UI settings.
            await _appServerClient.LogoutAsync(cancellationToken);
            return;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch
        {
            // Older CLI builds may not expose account/logout through app-server.
            // Fall back to the public CLI command for those installations.
        }

        var result = await RunAsync(["logout"], TimeSpan.FromSeconds(12), cancellationToken);
        if (result.ExitCode != 0)
        {
            var message = CleanAnsi($"{result.StdOut}\n{result.StdErr}").Trim();
            throw new InvalidOperationException(string.IsNullOrWhiteSpace(message)
                ? "退出 Codex 登录失败。"
                : message);
        }
    }

    public async Task StartLoginAsync(CancellationToken cancellationToken = default)
    {
        try
        {
            // Only skip the browser when the same app-server session can also
            // read rate limits. `codex login status` alone may report a stale
            // local login while the ChatGPT session still needs re-auth.
            try
            {
                var account = await _appServerClient.ReadAccountAsync(cancellationToken, refreshToken: false);
                if (account is not null)
                {
                    await _appServerClient.ReadUsageAsync(cancellationToken);
                    return;
                }
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch
            {
                // Continue with the official browser login flow.
            }

            // Use the same app-server process for OAuth callback and quota
            // requests. Do not treat `codex login status` alone as proof that
            // the app-server has a usable ChatGPT session.
            await _appServerClient.StartChatGptLoginAsync(cancellationToken);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (CodexAppServerException exception)
        {
            throw new InvalidOperationException(exception.Message, exception);
        }
    }

    private static async Task<bool> IsCliAvailableAsync(CancellationToken cancellationToken)
    {
        var result = await RunAsync(["--version"], TimeSpan.FromSeconds(5), cancellationToken);
        return result.ExitCode == 0 || !string.IsNullOrWhiteSpace(result.StdOut);
    }

    private static async Task<string> TryReadInteractiveStatusAsync(CancellationToken cancellationToken)
    {
        try
        {
            var result = await RunAsync([], TimeSpan.FromSeconds(6), cancellationToken, "/status\n/exit\n");
            return CleanAnsi($"{result.StdOut}\n{result.StdErr}");
        }
        catch
        {
            return string.Empty;
        }
    }

    private static async Task<ProcessResult> RunAsync(IReadOnlyList<string> arguments, TimeSpan timeout, CancellationToken cancellationToken, string? input = null)
    {
        using var process = new Process
        {
            StartInfo = CliCommand.CreateStartInfo(arguments, interactive: false, redirectStandardInput: input is not null),
        };
        process.Start();

        if (input is not null)
        {
            await process.StandardInput.WriteAsync(input);
            await process.StandardInput.FlushAsync();
            process.StandardInput.Close();
        }

        var outputTask = process.StandardOutput.ReadToEndAsync(cancellationToken);
        var errorTask = process.StandardError.ReadToEndAsync(cancellationToken);
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutCts.CancelAfter(timeout);
        try
        {
            await process.WaitForExitAsync(timeoutCts.Token);
        }
        catch (OperationCanceledException)
        {
            try { if (!process.HasExited) process.Kill(entireProcessTree: true); } catch { }
        }

        var output = await outputTask;
        var error = await errorTask;
        return new ProcessResult(process.HasExited ? process.ExitCode : -1, output, error);
    }

    private static string CleanAnsi(string value)
    {
        return Regex.Replace(value, @"\x1B(?:[@-Z\\-_]|\[[0-?]*[ -/]*[@-~])", string.Empty).Replace("\r", string.Empty);
    }

    private sealed record ProcessResult(int ExitCode, string StdOut, string StdErr);
}

public sealed class CodexOutputParser
{
    public UsageSnapshot Parse(string raw)
    {
        var text = raw.Replace("\r", string.Empty);
        var fiveHour = ParseWindowLine(text, "5h");
        var weekly = ParseWindowLine(text, "weekly");
        var knownWindows = new[] { fiveHour?.RemainingPercent, weekly?.RemainingPercent }
            .Where(value => value.HasValue).Select(value => value!.Value).ToArray();
        var remaining = knownWindows.Length > 0 ? knownWindows.Min() : ParseRemaining(text);
        var credit = ParseDecimal(text, @"(?im)\bcredits?\s*[:：]\s*\$?\s*(?<value>[0-9]+(?:[.,][0-9]+)?)");
        var resets = ParseInt(text, @"(?im)\b(?:available\s+)?resets?\s*(?:available)?\s*[:：]?\s*(?<value>\d+)");
        var model = ParseText(text, @"(?im)\bmodel\s*[:：]\s*(?<value>[^\r\n]+)") ?? "Codex";
        var plan = ParsePlan(text);
        var nextReset = ParseNextReset(text);
        var warning = remaining is null && credit is null && resets is null ? "没有识别到用量字段。" : null;

        return new UsageSnapshot(
            ParseText(text, @"(?im)\b(?:account|user)\s*[:：]\s*(?<value>[^\r\n]+)") ?? "已登录账户",
            ParseText(text, @"(?im)\bemail\s*[:：]\s*(?<value>[^\r\n]+)") ?? string.Empty,
            plan,
            model.Trim(),
            remaining,
            resets,
            nextReset,
            credit,
            DateTimeOffset.Now,
            UsageSource.Clipboard,
            warning)
        {
            FiveHourWindow = fiveHour,
            WeeklyWindow = weekly,
        };
    }

    private static UsageWindowSnapshot? ParseWindowLine(string text, string label)
    {
        var line = Regex.Match(text, $"(?im)^\\s*{Regex.Escape(label)}\\s+limit\\s*:.*?(?<value>\\d{{1,3}})\\s*%\\s*(?:left|remaining|available|剩余)(?<tail>[^\\r\\n]*)");
        if (!line.Success || !int.TryParse(line.Groups["value"].Value, out var remaining)) return null;

        DateTimeOffset? reset = null;
        var resetText = Regex.Match(line.Groups["tail"].Value, @"(?i)resets?\\s+(?<value>.+)$").Groups["value"].Value.Trim();
        if (!string.IsNullOrWhiteSpace(resetText)
            && DateTimeOffset.TryParse(resetText, CultureInfo.CurrentCulture, DateTimeStyles.AllowWhiteSpaces, out var parsed))
        {
            reset = parsed;
        }

        return new UsageWindowSnapshot(Math.Clamp(remaining, 0, 100), reset);
    }

    private static int? ParseRemaining(string text)
    {
        var left = Regex.Match(text, @"(?im)(?<value>\d{1,3})\s*%\s*(?:left|remaining|available|剩余)");
        if (left.Success) return Math.Clamp(int.Parse(left.Groups["value"].Value, CultureInfo.InvariantCulture), 0, 100);

        var used = Regex.Match(text, @"(?im)(?<value>\d{1,3})\s*%\s*(?:used|used\s+up|已使用)");
        return used.Success ? 100 - Math.Clamp(int.Parse(used.Groups["value"].Value, CultureInfo.InvariantCulture), 0, 100) : null;
    }

    private static decimal? ParseDecimal(string text, string pattern)
    {
        var match = Regex.Match(text, pattern);
        if (!match.Success) return null;
        return decimal.TryParse(match.Groups["value"].Value.Replace(',', '.'), NumberStyles.Any, CultureInfo.InvariantCulture, out var value) ? value : null;
    }

    private static int? ParseInt(string text, string pattern)
    {
        var match = Regex.Match(text, pattern);
        return match.Success && int.TryParse(match.Groups["value"].Value, out var value) ? value : null;
    }

    private static string? ParseText(string text, string pattern)
    {
        var match = Regex.Match(text, pattern);
        return match.Success ? match.Groups["value"].Value.Trim() : null;
    }

    private static PlanTier ParsePlan(string text)
    {
        if (Regex.IsMatch(text, @"(?i)pro\s*20x|20x")) return PlanTier.Pro20x;
        if (Regex.IsMatch(text, @"(?i)pro\s*5x|5x")) return PlanTier.Pro5x;
        if (Regex.IsMatch(text, @"(?i)\bpro\b")) return PlanTier.Pro;
        if (Regex.IsMatch(text, @"(?i)\benterprise\b")) return PlanTier.Enterprise;
        if (Regex.IsMatch(text, @"(?i)\bbusiness\b")) return PlanTier.Business;
        if (Regex.IsMatch(text, @"(?i)\bedu\b")) return PlanTier.Edu;
        if (Regex.IsMatch(text, @"(?i)\bplus\b")) return PlanTier.Plus;
        if (Regex.IsMatch(text, @"(?i)\bgo\b")) return PlanTier.Go;
        if (Regex.IsMatch(text, @"(?i)\bfree\b")) return PlanTier.Free;
        return PlanTier.Unknown;
    }

    private static DateTimeOffset? ParseNextReset(string text)
    {
        var iso = Regex.Match(text, @"(?<date>20\d{2}[-/]\d{1,2}[-/]\d{1,2}(?:[ T]\d{1,2}:\d{2}(?::\d{2})?)?)");
        if (iso.Success && DateTimeOffset.TryParse(iso.Groups["date"].Value, out var date)) return date;
        return null;
    }
}
