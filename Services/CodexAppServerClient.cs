using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text.Json;
using CodeXUsageFloat.Models;

namespace CodeXUsageFloat.Services;

public sealed record AppServerUsageResult(
    PlanTier Plan,
    string ModelName,
    int RemainingPercent,
    int? AvailableResetCount,
    DateTimeOffset? NextResetAt,
    decimal? CreditsRemaining)
{
    public UsageWindowSnapshot? FiveHourWindow { get; init; }
    public UsageWindowSnapshot? WeeklyWindow { get; init; }
}

public sealed record AppServerAccountResult(
    string? DisplayName,
    string? Email,
    PlanTier Plan);

public sealed record AppServerLoginCompletion(
    string? LoginId,
    bool Success,
    string? Error);

public sealed class CodexAppServerException : Exception
{
    public CodexAppServerException(string message) : base(message) { }
    public CodexAppServerException(string message, Exception innerException) : base(message, innerException) { }
}

/// <summary>
/// JSON-RPC client for the local Codex app-server. It never reads auth.json.
/// </summary>
public sealed class CodexAppServerClient : IDisposable
{
    private readonly CodexCliCommand _cliCommand = CodexCliCommand.Shared;
    private readonly SemaphoreSlim _connectionGate = new(1, 1);
    private readonly SemaphoreSlim _writeGate = new(1, 1);
    private readonly ConcurrentDictionary<long, TaskCompletionSource<JsonElement>> _pending = new();
    private readonly CancellationTokenSource _shutdown = new();

    private Process? _process;
    private StreamWriter? _input;
    private bool _initialized;
    private long _nextRequestId;
    private bool _disposed;
    private PlanTier _lastKnownPlan = PlanTier.Unknown;
    private string? _activeLoginId;
    private TaskCompletionSource<AppServerLoginCompletion>? _loginCompletion;

    public async Task<AppServerUsageResult> ReadUsageAsync(CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        await _connectionGate.WaitAsync(cancellationToken);
        try
        {
            await EnsureStartedAsync(cancellationToken);
            var result = await SendRequestAsync("account/rateLimits/read", new { }, cancellationToken);
            var parsed = ParseUsageResult(result);
            if (parsed.Plan != PlanTier.Unknown) _lastKnownPlan = parsed.Plan;
            return parsed with
            {
                Plan = parsed.Plan == PlanTier.Unknown ? _lastKnownPlan : parsed.Plan,
            };
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (CodexAppServerException)
        {
            StopProcess();
            throw;
        }
        catch (Exception exception)
        {
            StopProcess();
            throw new CodexAppServerException("Codex app-server 不可用。", exception);
        }
        finally
        {
            _connectionGate.Release();
        }
    }

    public async Task<AppServerAccountResult?> ReadAccountAsync(
        CancellationToken cancellationToken = default,
        bool refreshToken = false)
    {
        ThrowIfDisposed();
        await _connectionGate.WaitAsync(cancellationToken);
        try
        {
            await EnsureStartedAsync(cancellationToken);
            var result = await SendRequestAsync(
                "account/read",
                new { refreshToken },
                cancellationToken);

            if (!TryGetObject(result, "account", out var account)) return null;

            var displayName = GetString(account, "name")
                ?? GetString(account, "displayName")
                ?? GetString(account, "fullName");
            var email = GetString(account, "email");
            var plan = ParsePlanFromObject(account);
            if (plan != PlanTier.Unknown) _lastKnownPlan = plan;
            else plan = _lastKnownPlan;
            return new AppServerAccountResult(displayName, email, plan);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (CodexAppServerException)
        {
            StopProcess();
            throw;
        }
        catch (Exception exception)
        {
            StopProcess();
            throw new CodexAppServerException("Codex app-server account/read 不可用。", exception);
        }
        finally
        {
            _connectionGate.Release();
        }
    }

    public async Task StartChatGptLoginAsync(CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        await _connectionGate.WaitAsync(cancellationToken);
        string? loginId = null;
        try
        {
            await EnsureStartedAsync(cancellationToken);
            var completion = new TaskCompletionSource<AppServerLoginCompletion>(TaskCreationOptions.RunContinuationsAsynchronously);
            _loginCompletion = completion;

            var result = await SendRequestAsync(
                "account/login/start",
                new
                {
                    type = "chatgpt",
                    useHostedLoginSuccessPage = true,
                    appBrand = "chatgpt",
                },
                cancellationToken);

            loginId = GetString(result, "loginId");
            _activeLoginId = loginId;
            var authUrl = GetString(result, "authUrl");
            if (string.IsNullOrWhiteSpace(authUrl))
            {
                throw new CodexAppServerException("Codex 没有返回 ChatGPT 登录地址。");
            }

            Process.Start(new ProcessStartInfo(authUrl) { UseShellExecute = true });
            AppServerLoginCompletion completed;
            try
            {
                completed = await completion.Task.WaitAsync(TimeSpan.FromSeconds(120), cancellationToken);
            }
            catch (TimeoutException)
            {
                throw new CodexAppServerException("等待浏览器登录回调超时，请重新点击登录。");
            }

            if (!completed.Success)
            {
                throw new CodexAppServerException(completed.Error ?? "ChatGPT 浏览器登录没有完成。");
            }
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (CodexAppServerException)
        {
            StopProcess();
            throw;
        }
        catch (Exception exception)
        {
            StopProcess();
            throw new CodexAppServerException("Codex ChatGPT 登录流程失败。", exception);
        }
        finally
        {
            if (loginId is not null && _loginCompletion is { Task.IsCompleted: false })
            {
                try
                {
                    await SendRequestAsync(
                        "account/login/cancel",
                        new { loginId },
                        CancellationToken.None);
                }
                catch
                {
                }
            }

            _loginCompletion = null;
            _activeLoginId = null;
            _connectionGate.Release();
        }
    }

    public async Task LogoutAsync(CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        await _connectionGate.WaitAsync(cancellationToken);
        try
        {
            await EnsureStartedAsync(cancellationToken);
            await SendRequestAsync("account/logout", null, cancellationToken);
            _lastKnownPlan = PlanTier.Unknown;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (CodexAppServerException)
        {
            StopProcess();
            throw;
        }
        catch (Exception exception)
        {
            StopProcess();
            throw new CodexAppServerException("Codex app-server account/logout 不可用。", exception);
        }
        finally
        {
            _connectionGate.Release();
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _shutdown.Cancel();
        StopProcess();
        _connectionGate.Dispose();
        _writeGate.Dispose();
        _shutdown.Dispose();
    }

    private async Task EnsureStartedAsync(CancellationToken cancellationToken)
    {
        if (_process?.HasExited == false && _initialized) return;

        StopProcess();
        var startInfo = _cliCommand.CreateStartInfo(
            ["app-server", "--listen", "stdio://"],
            interactive: false,
            redirectStandardInput: true);

        var process = new Process { StartInfo = startInfo, EnableRaisingEvents = true };
        if (!process.Start()) throw new CodexAppServerException("无法启动 Codex app-server。");

        _process = process;
        _input = process.StandardInput;
        _initialized = false;
        process.Exited += (_, _) => HandleProcessExit(process);
        _ = ReadOutputAsync(process, _shutdown.Token);
        _ = DrainErrorAsync(process, _shutdown.Token);

        var initialize = await SendRequestAsync(
            "initialize",
            new
            {
                clientInfo = new
                {
                    name = "codex-usage-float",
                    title = "CodeX Usage Float",
                    version = "0.1.0",
                },
            },
            cancellationToken);

        if (initialize.ValueKind != JsonValueKind.Object)
        {
            throw new CodexAppServerException("Codex app-server 初始化返回格式无效。");
        }

        await SendNotificationAsync("initialized", new { }, cancellationToken);
        _initialized = true;
    }

    private async Task<JsonElement> SendRequestAsync(string method, object? parameters, CancellationToken cancellationToken)
    {
        if (_input is null || _process?.HasExited != false)
        {
            throw new CodexAppServerException("Codex app-server 进程已退出。");
        }

        var requestId = Interlocked.Increment(ref _nextRequestId);
        var completion = new TaskCompletionSource<JsonElement>(TaskCreationOptions.RunContinuationsAsynchronously);
        _pending[requestId] = completion;

        try
        {
            var request = new Dictionary<string, object?>
            {
                ["id"] = requestId,
                ["method"] = method,
            };
            if (parameters is not null) request["params"] = parameters;
            await WriteAsync(request, cancellationToken);

            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(TimeSpan.FromSeconds(10));
            return await completion.Task.WaitAsync(timeout.Token);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new CodexAppServerException($"Codex app-server 请求超时：{method}");
        }
        finally
        {
            _pending.TryRemove(requestId, out _);
        }
    }

    private async Task SendNotificationAsync(string method, object parameters, CancellationToken cancellationToken)
    {
        await WriteAsync(new { method, @params = parameters }, cancellationToken);
    }

    private async Task WriteAsync(object message, CancellationToken cancellationToken)
    {
        if (_input is null) throw new CodexAppServerException("Codex app-server 输入流不可用。");
        var json = JsonSerializer.Serialize(message);
        await _writeGate.WaitAsync(cancellationToken);
        try
        {
            await _input.WriteLineAsync(json.AsMemory(), cancellationToken);
            await _input.FlushAsync(cancellationToken);
        }
        finally
        {
            _writeGate.Release();
        }
    }

    private async Task ReadOutputAsync(Process process, CancellationToken cancellationToken)
    {
        try
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                var line = await process.StandardOutput.ReadLineAsync(cancellationToken);
                if (line is null) break;
                HandleMessage(line);
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception exception)
        {
            FailPending(new CodexAppServerException("读取 Codex app-server 响应失败。", exception));
        }
        finally
        {
            if (ReferenceEquals(_process, process))
            {
                _initialized = false;
                FailPending(new CodexAppServerException("Codex app-server 已退出。"));
            }
        }
    }

    private static async Task DrainErrorAsync(Process process, CancellationToken cancellationToken)
    {
        try
        {
            while (!cancellationToken.IsCancellationRequested && await process.StandardError.ReadLineAsync(cancellationToken) is not null)
            {
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch
        {
        }
    }

    private void HandleMessage(string line)
    {
        JsonDocument? document = null;
        try
        {
            document = JsonDocument.Parse(line);
            var root = document.RootElement;
            if (!root.TryGetProperty("id", out var idElement) || !idElement.TryGetInt64(out var requestId))
            {
                if (root.TryGetProperty("method", out var method)
                    && method.ValueKind == JsonValueKind.String
                    && root.TryGetProperty("params", out var parameters))
                {
                    var methodName = method.GetString();
                    if (methodName == "account/login/completed")
                    {
                        var loginId = GetString(parameters, "loginId");
                        var matches = _activeLoginId is null
                            || loginId is null
                            || string.Equals(_activeLoginId, loginId, StringComparison.Ordinal);
                        if (matches && _loginCompletion is not null)
                        {
                            var success = parameters.TryGetProperty("success", out var successValue)
                                && successValue.ValueKind == JsonValueKind.True;
                            _loginCompletion.TrySetResult(new AppServerLoginCompletion(
                                loginId,
                                success,
                                GetString(parameters, "error")));
                        }
                    }
                    else if (methodName == "account/updated")
                    {
                        // The documented account/updated notification is emitted
                        // immediately after login/logout and carries planType.
                        if (parameters.TryGetProperty("planType", out var planType))
                        {
                            _lastKnownPlan = ParsePlanValue(planType);
                        }
                        else
                        {
                            var plan = ParsePlanFromObject(parameters);
                            if (plan != PlanTier.Unknown) _lastKnownPlan = plan;
                        }
                    }
                }

                return;
            }
            if (!_pending.TryGetValue(requestId, out var completion)) return;

            if (root.TryGetProperty("error", out var error))
            {
                var message = error.TryGetProperty("message", out var messageElement) ? messageElement.GetString() : null;
                completion.TrySetException(new CodexAppServerException(message ?? "Codex app-server 请求失败。"));
            }
            else if (root.TryGetProperty("result", out var result))
            {
                completion.TrySetResult(result.Clone());
            }
            else
            {
                completion.TrySetException(new CodexAppServerException("Codex app-server 响应缺少 result。"));
            }
        }
        catch (JsonException)
        {
        }
        finally
        {
            document?.Dispose();
        }
    }

    private void HandleProcessExit(Process process)
    {
        if (!ReferenceEquals(_process, process)) return;
        _initialized = false;
        FailPending(new CodexAppServerException("Codex app-server 已退出。"));
    }

    private void FailPending(Exception exception)
    {
        foreach (var pair in _pending)
        {
            if (_pending.TryRemove(pair.Key, out var completion)) completion.TrySetException(exception);
        }
    }

    private void StopProcess()
    {
        _initialized = false;
        _input = null;
        _lastKnownPlan = PlanTier.Unknown;
        var process = _process;
        _process = null;
        FailPending(new CodexAppServerException("Codex app-server 已停止。"));
        if (process is null) return;
        try
        {
            if (!process.HasExited) process.Kill(entireProcessTree: true);
        }
        catch
        {
        }
        finally
        {
            process.Dispose();
        }
    }

    private static AppServerUsageResult ParseUsageResult(JsonElement result)
    {
        var payload = FindPreferredPayload(result);
        if (payload is null) throw new CodexAppServerException("Codex app-server 未返回可用的额度窗口。");

        var primary = ParseWindow(payload.Value, "primary");
        var secondary = ParseWindow(payload.Value, "secondary");
        var windows = new[] { primary, secondary }.Where(window => window is not null).Select(window => window!).ToArray();
        if (windows.Length == 0) throw new CodexAppServerException("Codex app-server 未返回 primary 或 secondary 额度窗口。");

        var remaining = windows.Min(window => Math.Clamp(100 - window.UsedPercent, 0, 100));
        var resetAt = windows.Where(window => window.ResetsAt.HasValue).Select(window => window.ResetsAt!.Value).OrderBy(value => value).FirstOrDefault();
        var resetCount = TryGetObject(result, "rateLimitResetCredits", out var credits) ? GetInt(credits, "availableCount") : null;
        var plan = ParsePlanFromObject(payload.Value);
        if (plan == PlanTier.Unknown) plan = ParsePlanFromObject(result);
        var model = GetString(payload.Value, "limitName") ?? "Codex";
        var creditsRemaining = TryGetObject(payload.Value, "credits", out var creditDetails)
            ? GetDecimal(creditDetails, "balance")
            : null;
        return new AppServerUsageResult(plan, model, remaining, resetCount, resetAt, creditsRemaining)
        {
            // Codex exposes the rolling five-hour and weekly windows as
            // primary and secondary respectively.
            FiveHourWindow = primary is null ? null : new UsageWindowSnapshot(100 - primary.UsedPercent, primary.ResetsAt),
            WeeklyWindow = secondary is null ? null : new UsageWindowSnapshot(100 - secondary.UsedPercent, secondary.ResetsAt),
        };
    }

    private static JsonElement? FindPreferredPayload(JsonElement result)
    {
        if (TryGetObject(result, "rateLimitsByLimitId", out var byId))
        {
            var properties = byId.EnumerateObject().ToArray();
            var preferred = properties.FirstOrDefault(property =>
            {
                var id = property.Name.ToLowerInvariant();
                var name = GetString(property.Value, "limitName")?.ToLowerInvariant() ?? string.Empty;
                return (id == "codex" || id.Contains("codex") || name.Contains("codex")) && !id.Contains("spark") && !name.Contains("spark");
            });
            if (preferred.Value.ValueKind != JsonValueKind.Undefined) return preferred.Value;
            if (properties.Length > 0) return properties[0].Value;
        }

        return TryGetObject(result, "rateLimits", out var rateLimits) ? rateLimits : null;
    }

    private static UsageWindow? ParseWindow(JsonElement payload, string propertyName)
    {
        if (!TryGetObject(payload, propertyName, out var value)) return null;
        var used = GetDouble(value, "usedPercent");
        if (!used.HasValue) return null;
        DateTimeOffset? reset = null;
        var timestamp = GetDouble(value, "resetsAt");
        if (timestamp.HasValue && timestamp.Value > 0)
        {
            try { reset = DateTimeOffset.FromUnixTimeSeconds((long)timestamp.Value); } catch (ArgumentOutOfRangeException) { }
        }
        return new UsageWindow(Math.Clamp((int)Math.Round(used.Value), 0, 100), reset);
    }

    private static PlanTier ParsePlan(string? value)
    {
        var plan = value?.Replace("_", string.Empty).Replace("-", string.Empty).Replace(" ", string.Empty).ToLowerInvariant() ?? string.Empty;
        if (plan.Contains("20x")) return PlanTier.Pro20x;
        if (plan.Contains("5x")) return PlanTier.Pro5x;
        if (plan.Contains("pro")) return PlanTier.Pro;
        if (plan.Contains("enterprise")) return PlanTier.Enterprise;
        if (plan.Contains("business")) return PlanTier.Business;
        if (plan.Contains("edu")) return PlanTier.Edu;
        if (plan.Contains("plus")) return PlanTier.Plus;
        if (plan == "go" || plan.Contains("chatgptgo")) return PlanTier.Go;
        if (plan.Contains("free")) return PlanTier.Free;
        return PlanTier.Unknown;
    }

    private static PlanTier ParsePlanFromObject(JsonElement value)
    {
        if (value.ValueKind != JsonValueKind.Object) return PlanTier.Unknown;

        // Different Codex CLI/app-server versions have used different names
        // for this field. Keep the UI independent from any one response shape.
        string[] planKeys =
        [
            "planType", "plan_type", "plan", "subscriptionType", "subscription_type",
            "subscription", "tier", "product", "productTier", "product_tier",
        ];

        foreach (var key in planKeys)
        {
            if (!value.TryGetProperty(key, out var candidate)) continue;
            var plan = ParsePlanValue(candidate);
            if (plan != PlanTier.Unknown) return plan;
        }

        return PlanTier.Unknown;
    }

    private static PlanTier ParsePlanValue(JsonElement value)
    {
        if (value.ValueKind == JsonValueKind.String) return ParsePlan(value.GetString());
        if (value.ValueKind != JsonValueKind.Object) return PlanTier.Unknown;

        foreach (var key in new[] { "type", "name", "id", "slug", "code", "value" })
        {
            if (!value.TryGetProperty(key, out var candidate) || candidate.ValueKind != JsonValueKind.String) continue;
            var plan = ParsePlan(candidate.GetString());
            if (plan != PlanTier.Unknown) return plan;
        }

        return PlanTier.Unknown;
    }

    private static bool TryGetObject(JsonElement parent, string propertyName, out JsonElement value)
    {
        if (parent.ValueKind == JsonValueKind.Object && parent.TryGetProperty(propertyName, out value) && value.ValueKind == JsonValueKind.Object) return true;
        value = default;
        return false;
    }

    private static string? GetString(JsonElement parent, string propertyName)
    {
        return parent.TryGetProperty(propertyName, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
    }

    private static double? GetDouble(JsonElement parent, string propertyName)
    {
        if (!parent.TryGetProperty(propertyName, out var value)) return null;
        if (value.ValueKind == JsonValueKind.Number && value.TryGetDouble(out var number)) return number;
        return null;
    }

    private static int? GetInt(JsonElement parent, string propertyName)
    {
        if (!parent.TryGetProperty(propertyName, out var value)) return null;
        if (value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out var number)) return number;
        return null;
    }

    private static decimal? GetDecimal(JsonElement parent, string propertyName)
    {
        if (!parent.TryGetProperty(propertyName, out var value)) return null;
        if (value.ValueKind == JsonValueKind.Number && value.TryGetDecimal(out var number)) return number;
        if (value.ValueKind == JsonValueKind.String
            && decimal.TryParse(value.GetString(), NumberStyles.Number, CultureInfo.InvariantCulture, out var textNumber))
        {
            return textNumber;
        }

        return null;
    }

    private void ThrowIfDisposed()
    {
        if (_disposed) throw new ObjectDisposedException(nameof(CodexAppServerClient));
    }

    private sealed record UsageWindow(int UsedPercent, DateTimeOffset? ResetsAt);
}
