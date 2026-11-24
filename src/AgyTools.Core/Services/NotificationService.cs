using System.Diagnostics;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using AgyTools.Core.Models;

namespace AgyTools.Core.Services;

public sealed record DiscoveredConversation(string ConversationId, string UpdatedAt, bool HasTranscript, string Title = "");

public sealed record QuotaTransition(string Email, string Bucket, int Previous, int Current, bool IsDepleted, bool IsIncreased);

public sealed class QuotaAlertTracker
{
    private readonly Dictionary<(string Email, string Bucket), int> _known = new();

    private static int? ToPercent(QuotaBucket bucket) =>
        bucket.RemainingFraction is >= 0 and <= 1 && double.IsFinite(bucket.RemainingFraction.Value)
            ? (int)Math.Round(bucket.RemainingFraction.Value * 100.0)
            : null;

    public void SeedSnapshot(string email, QuotaSnapshot? snapshot)
    {
        if (string.IsNullOrWhiteSpace(email) || snapshot is null) return;
        var norm = email.Trim().ToLowerInvariant();
        foreach (var (key, bucket) in snapshot.Quota)
        {
            var pct = ToPercent(bucket);
            if (pct.HasValue) _known[(norm, key.Trim().ToLowerInvariant())] = pct.Value;
        }
    }

    public List<QuotaTransition> EvaluateSnapshot(string email, QuotaSnapshot? snapshot)
    {
        var list = new List<QuotaTransition>();
        if (string.IsNullOrWhiteSpace(email) || snapshot is null) return list;
        var norm = email.Trim().ToLowerInvariant();
        foreach (var (key, bucket) in snapshot.Quota)
        {
            var pct = ToPercent(bucket);
            if (!pct.HasValue) continue;
            var pair = (norm, key.Trim().ToLowerInvariant());
            if (_known.TryGetValue(pair, out var prev))
            {
                var depleted = prev > 0 && pct.Value == 0;
                var increased = pct.Value > prev;
                if (depleted || increased)
                    list.Add(new QuotaTransition(email, key, prev, pct.Value, depleted, increased));
            }
            _known[pair] = pct.Value;
        }
        return list;
    }
}

public sealed class DeliveryException : DomainException
{
    public string DeliveryStatus { get; }

    public DeliveryException(string status, string message)
        : base("telegram_" + status, message)
    {
        DeliveryStatus = status;
    }
}

public sealed class TelegramCredentialsStore
{
    private static readonly byte[] Entropy = Encoding.UTF8.GetBytes("agytools.telegram.v1");
    private readonly string _path;
    private readonly string _lockPath;

    public TelegramCredentialsStore(AppPaths paths)
    {
        _path = Path.Combine(paths.TelegramDirectory, "credentials.json");
        _lockPath = Path.Combine(paths.TelegramDirectory, "credentials.lock");
    }

    public static (string Token, string ChatId) Validate(string? token, string? chatId)
    {
        var t = (token ?? string.Empty).Trim();
        var c = (chatId ?? string.Empty).Trim();
        if (string.IsNullOrEmpty(t) || !t.Contains(':') ||
            t.Any(ch => !char.IsAsciiLetterOrDigit(ch) && ch is not (':' or '_' or '-')))
        {
            throw new DeliveryException("failed", "Bot Token format is invalid.");
        }
        if (string.IsNullOrEmpty(c) || c.Any(char.IsWhiteSpace))
            throw new DeliveryException("failed", "Chat ID is missing or invalid.");
        return (t, c);
    }

    public void Save(string botToken, string chatId)
    {
        var (token, chat) = Validate(botToken, chatId);
        var plain = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new { bot_token = token, chat_id = chat }));
        try
        {
            var cipher = WinDpapi.Protect(plain, Entropy);
            using var _ = new FileMutexLock(_lockPath);
            AtomicFiles.WriteJsonAtomic(_path, new { version = 1, dpapi = Convert.ToBase64String(cipher) });
        }
        finally
        {
            CryptographicOperations.ZeroMemory(plain);
        }
    }

    public void Clear()
    {
        using var _ = new FileMutexLock(_lockPath);
        if (File.Exists(_path)) File.Delete(_path);
    }

    public (string Token, string ChatId) LoadStored()
    {
        if (!File.Exists(_path)) return ("", "");
        byte[]? plain = null;
        try
        {
            var node = JsonNode.Parse(File.ReadAllText(_path)) as JsonObject ?? throw new InvalidDataException();
            if (node["version"]?.GetValue<int>() != 1) throw new InvalidDataException();
            var b64 = node["dpapi"]?.GetValue<string>() ?? throw new InvalidDataException();
            plain = WinDpapi.Unprotect(Convert.FromBase64String(b64), Entropy);
            var inner = JsonNode.Parse(plain) as JsonObject ?? throw new InvalidDataException();
            return (inner["bot_token"]?.GetValue<string>() ?? "", inner["chat_id"]?.GetValue<string>() ?? "");
        }
        catch
        {
            throw new DeliveryException("failed", "Stored Telegram credentials could not be decrypted under this Windows user.");
        }
        finally
        {
            if (plain is not null) CryptographicOperations.ZeroMemory(plain);
        }
    }

    public (string Token, string ChatId) Get()
    {
        var t = (Environment.GetEnvironmentVariable("AGYTOOLS_TG_BOT_TOKEN") ?? "").Trim();
        var c = (Environment.GetEnvironmentVariable("AGYTOOLS_TG_CHAT_ID") ?? "").Trim();
        if (string.IsNullOrEmpty(t) && string.IsNullOrEmpty(c))
            (t, c) = LoadStored();
        return Validate(t, c);
    }

    public bool IsConfigured()
    {
        try
        {
            var (t, c) = Get();
            return !string.IsNullOrEmpty(t) && !string.IsNullOrEmpty(c);
        }
        catch { return false; }
    }
}

public sealed class NotificationService
{
    private static readonly HashSet<string> ValidStopReasons = new(StringComparer.Ordinal) { "NO_TOOL_CALL", "model_stop" };

    private readonly StateStore _store;
    private readonly TelegramCredentialsStore _creds;
    private readonly Func<string, CancellationToken, Task<long>>? _customSender;
    private readonly HttpClient _http;
    private readonly string _deliveriesDir;

    public NotificationService(StateStore store, HttpClient? httpClient = null, Func<string, CancellationToken, Task<long>>? customSender = null)
    {
        _store = store;
        _creds = new TelegramCredentialsStore(store.Paths);
        _http = httpClient ?? new HttpClient();
        _customSender = customSender;
        _deliveriesDir = Path.Combine(store.Paths.TelegramDirectory, "deliveries");
    }

    public TelegramCredentialsStore Credentials => _creds;

    public static List<DiscoveredConversation> DiscoverConversations(string? brainDir = null, int limit = 30)
    {
        var root = brainDir ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".gemini", "antigravity-cli", "brain");
        if (!Directory.Exists(root)) return [];
        var found = new List<(DateTimeOffset Mtime, DiscoveredConversation Item)>();
        foreach (var dir in Directory.EnumerateDirectories(root))
        {
            var name = Path.GetFileName(dir);
            if (!Guid.TryParse(name, out var guid)) continue;
            var transcript = Path.Combine(dir, ".system_generated", "logs", "transcript.jsonl");
            var hasTx = File.Exists(transcript);
            var mtime = hasTx ? File.GetLastWriteTimeUtc(transcript) : Directory.GetLastWriteTimeUtc(dir);
            var title = TryReadConversationTitle(dir) ?? $"对话 {guid.ToString("D")[..8]}";
            found.Add((new DateTimeOffset(mtime, TimeSpan.Zero),
                new DiscoveredConversation(guid.ToString("D"), new DateTimeOffset(mtime, TimeSpan.Zero).ToString("O"), hasTx, title)));
        }
        return found.OrderByDescending(x => x.Mtime).Take(limit).Select(x => x.Item).ToList();
    }

    private static string? TryReadConversationTitle(string conversationDir)
    {
        foreach (var candidate in new[] { "task.md", "implementation_plan.md", "walkthrough.md" })
        {
            var path = Path.Combine(conversationDir, candidate);
            if (!File.Exists(path)) continue;
            try
            {
                using var reader = new StreamReader(path, Encoding.UTF8);
                for (var i = 0; i < 8; i++)
                {
                    var line = reader.ReadLine();
                    if (line is null) break;
                    var trimmed = line.Trim();
                    if (trimmed.StartsWith('#'))
                    {
                        var heading = trimmed.TrimStart('#', ' ', '\t').Trim();
                        if (!string.IsNullOrWhiteSpace(heading))
                            return heading.Length > 48 ? heading[..48] + "…" : heading;
                    }
                }
            }
            catch { }
        }
        return null;
    }

    private static readonly string[] ExplicitTurnIdFields =
        ["turnId", "turn_id", "executionId", "execution_id", "responseId", "response_id", "messageId", "message_id", "eventId", "event_id"];

    private static readonly string[] SessionScopeFields =
        ["sessionId", "session_id", "runId", "run_id"];

    /// <summary>
    /// Computes an immutable, cross-resume-unique turn key using only fields carried on the Stop event itself.
    /// Never reads mutable live transcript tail, and NEVER relies on bare `executionNum` alone (which Google's
    /// Stop hook contract does not guarantee unique across resumed sessions of the same conversation).
    /// Returns null when the event cannot reliably identify a unique turn (caller falls back to preview-only).
    /// </summary>
    public static string? ComputeTurnKey(JsonObject evt)
    {
        string? sessionScope = null;
        foreach (var sf in SessionScopeFields)
        {
            var s = evt[sf]?.GetValue<string>()?.Trim();
            if (!string.IsNullOrEmpty(s)) { sessionScope = s; break; }
        }

        // Priority 1: Explicit globally/conversation-unique turn/execution/message/event ID
        foreach (var field in ExplicitTurnIdFields)
        {
            var val = evt[field]?.GetValue<string>()?.Trim();
            if (!string.IsNullOrEmpty(val))
                return sessionScope is not null ? $"session:{sessionScope}:id:{val}" : $"id:{val}";
        }

        int? execNum = evt["executionNum"] is JsonValue ev && ev.TryGetValue<int>(out var n) && n >= 1 ? n : null;
        var ts = (evt["timestamp"]?.GetValue<string>() ?? evt["createdAt"]?.GetValue<string>())?.Trim();

        // Priority 2: Session-scoped executionNum (distinct across resumed sessions because sessionId/runId changes)
        if (sessionScope is not null && execNum.HasValue)
            return $"session:{sessionScope}:exec:{execNum.Value}";

        // Priority 3: Immutable event creation timestamp (optionally paired with executionNum)
        if (!string.IsNullOrEmpty(ts))
        {
            var core = execNum.HasValue ? $"ts:{ts}:exec:{execNum.Value}" : $"ts:{ts}";
            return sessionScope is not null ? $"session:{sessionScope}:{core}" : core;
        }

        // Bare executionNum without sessionId/runId or timestamp can collide across resumed sessions -> preview-only!
        return null;
    }

    public JsonObject EvaluateStopEvent(JsonObject evt, bool checkEnabled = true)
    {
        var doc = _store.ReadSnapshot();
        if (checkEnabled && !doc.Preferences.TelegramEnabled)
            return new JsonObject { ["status"] = "ignored", ["reason"] = "disabled" };

        var reason = evt["terminationReason"]?.GetValue<string>();
        var fullyIdle = evt["fullyIdle"] is JsonValue fi && fi.TryGetValue<bool>(out var idle) && idle;
        var cont = evt["continuationActive"] is JsonValue ca && ca.TryGetValue<bool>(out var active) && active;
        var error = evt["error"]?.GetValue<string>();
        if (reason is null || !ValidStopReasons.Contains(reason) || !fullyIdle || cont || !string.IsNullOrEmpty(error))
            return new JsonObject { ["status"] = "ignored", ["reason"] = "not_normal_and_idle" };

        string cid;
        try { cid = Validation.ValidateConversationId(evt["conversationId"]?.GetValue<string>()); }
        catch (DomainException) { return new JsonObject { ["status"] = "ignored", ["reason"] = "invalid_conversation_id" }; }

        var binding = doc.Bindings.FirstOrDefault(b => b.Conversation.Equals(cid, StringComparison.OrdinalIgnoreCase));
        if (binding is null)
            return new JsonObject { ["status"] = "ignored", ["reason"] = "not_bound" };

        var message = $"AGY 任务已完成 · {binding.Alias}\n时间：{DateTimeOffset.Now:HH:mm:ss}";
        var turnKey = ComputeTurnKey(evt);
        if (turnKey is null)
        {
            return checkEnabled
                ? new JsonObject { ["status"] = "ignored", ["reason"] = "unstable_turn_key", ["conversation_id"] = cid }
                : new JsonObject { ["status"] = "preview_only", ["reason"] = "unstable_turn_key", ["conversation_id"] = cid, ["alias"] = binding.Alias, ["message"] = message };
        }

        return new JsonObject
        {
            ["status"] = "ready",
            ["conversation_id"] = cid,
            ["alias"] = binding.Alias,
            ["turn_key"] = turnKey,
            ["message"] = message,
        };
    }

    public async Task<JsonObject> HandleStopAsync(JsonObject evt, bool send = false, CancellationToken cancellationToken = default)
    {
        var verdict = EvaluateStopEvent(evt, checkEnabled: send);
        if (verdict["status"]?.GetValue<string>() != "ready") return verdict;
        var cid = verdict["conversation_id"]!.GetValue<string>();
        var turnKey = verdict["turn_key"]!.GetValue<string>();
        var message = verdict["message"]!.GetValue<string>();
        if (!send)
        {
            return new JsonObject
            {
                ["status"] = "prepared",
                ["conversation_id"] = cid,
                ["turn_key"] = turnKey,
                ["message"] = message,
            };
        }

        var keyHash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes($"{cid}\0{turnKey}"))).ToLowerInvariant();
        var recordPath = Path.Combine(_deliveriesDir, keyHash + ".json");
        var lockPath = Path.Combine(_deliveriesDir, keyHash + ".lock");
        using var _ = new FileMutexLock(lockPath);
        if (File.Exists(recordPath))
        {
            string prev = "unknown";
            try { prev = (JsonNode.Parse(File.ReadAllText(recordPath)) as JsonObject)?["status"]?.GetValue<string>() ?? "unknown"; } catch { }
            return new JsonObject { ["status"] = "ignored", ["reason"] = "already_attempted", ["previous"] = prev };
        }

        // Persist `unknown` BEFORE network call so crashes/timeouts never duplicate-send!
        var record = new JsonObject
        {
            ["status"] = "unknown",
            ["conversation_id"] = cid,
            ["turn_key"] = turnKey,
            ["attempted_at"] = DateTimeOffset.UtcNow.ToString("O"),
        };
        AtomicFiles.WriteTextAtomic(recordPath, record.ToJsonString(AtomicFiles.JsonIndented) + "\n");
        try
        {
            var msgId = await SendTextAsync(message, cancellationToken);
            record["status"] = "sent";
            record["message_id"] = msgId;
        }
        catch (DeliveryException ex)
        {
            record["status"] = ex.DeliveryStatus;
            record["error"] = ex.Message;
        }
        catch
        {
            record["status"] = "unknown";
            record["error"] = "Send outcome unknown; not retrying automatically.";
        }
        AtomicFiles.WriteTextAtomic(recordPath, record.ToJsonString(AtomicFiles.JsonIndented) + "\n");
        return record;
    }

    public async Task<JsonObject> SendTestAsync(bool send = false, string alias = "测试对话", CancellationToken cancellationToken = default)
    {
        var msg = $"AGY 工具箱测试通知 · {Validation.ValidateLabel(alias)}\n时间：{DateTimeOffset.Now:HH:mm:ss}";
        if (!send) return new JsonObject { ["status"] = "preview", ["message"] = msg };
        var id = await SendTextAsync(msg, cancellationToken);
        return new JsonObject { ["status"] = "sent", ["message_id"] = id, ["message"] = msg };
    }

    public async Task<long> SendTextAsync(string text, CancellationToken cancellationToken = default)
    {
        if (_customSender is not null) return await _customSender(text, cancellationToken);
        var (token, chat) = _creds.Get();
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        cts.CancelAfter(TimeSpan.FromSeconds(8));
        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Post, $"https://api.telegram.org/bot{token}/sendMessage")
            {
                Content = new StringContent(
                    new JsonObject { ["chat_id"] = chat, ["text"] = text }.ToJsonString(),
                    Encoding.UTF8,
                    "application/json"),
            };
            using var resp = await _http.SendAsync(req, HttpCompletionOption.ResponseContentRead, cts.Token);
            var code = (int)resp.StatusCode;
            if (!resp.IsSuccessStatusCode)
                throw new DeliveryException(code is >= 400 and < 500 ? "failed" : "unknown", $"Telegram HTTP {code}");
            var node = JsonNode.Parse(await resp.Content.ReadAsStringAsync(cts.Token)) as JsonObject;
            if (node?["ok"] is JsonValue okVal && okVal.TryGetValue<bool>(out var ok))
            {
                if (ok && node["result"]?["message_id"] is JsonValue idVal && idVal.TryGetValue<long>(out var msgId))
                    return msgId;
                if (!ok) throw new DeliveryException("failed", "Telegram rejected the message.");
            }
            throw new DeliveryException("unknown", "Telegram response could not confirm delivery.");
        }
        catch (DeliveryException) { throw; }
        catch
        {
            throw new DeliveryException("unknown", "Network or response failure; outcome unknown, not retrying.");
        }
    }

    public void SpawnDetachedWorker(JsonObject evt)
    {
        var queueDir = Path.Combine(_store.Paths.TelegramDirectory, "queue");
        Directory.CreateDirectory(queueDir);
        var file = Path.Combine(queueDir, $"evt-{Guid.NewGuid():N}.json");
        var minimal = new JsonObject();
        foreach (var k in new[]
        {
            "conversationId", "terminationReason", "fullyIdle", "error", "continuationActive",
            "executionNum", "hookEventName", "timestamp", "createdAt",
            "turnId", "turn_id", "executionId", "execution_id", "responseId", "response_id",
            "messageId", "message_id", "eventId", "event_id",
            "sessionId", "session_id", "runId", "run_id",
        })
        {
            if (evt.TryGetPropertyValue(k, out var val) && val is not null)
                minimal[k] = val.DeepClone();
        }
        AtomicFiles.WriteTextAtomic(file, minimal.ToJsonString());
        var exe = Environment.ProcessPath;
        if (string.IsNullOrEmpty(exe)) return;
        try
        {
            var psi = new ProcessStartInfo(exe) { UseShellExecute = false, CreateNoWindow = true };
            psi.ArgumentList.Add("--state-dir");
            psi.ArgumentList.Add(_store.Paths.RootDirectory);
            psi.ArgumentList.Add("hook-worker");
            psi.ArgumentList.Add(file);
            Process.Start(psi);
        }
        catch
        {
            try { File.Delete(file); } catch { }
        }
    }
}

public static class WorkspaceHookManager
{
    public static string TargetPath(string workspace)
    {
        if (string.IsNullOrWhiteSpace(workspace) || !Directory.Exists(workspace))
            throw new DomainException("invalid_workspace", "Choose an existing workspace directory.");
        return Path.Combine(Path.GetFullPath(workspace), ".agents", "hooks.json");
    }

    private static (string Raw, JsonObject Doc) ReadExisting(string target)
    {
        if (!File.Exists(target)) return ("", new JsonObject());
        var raw = File.ReadAllText(target, Encoding.UTF8);
        if (string.IsNullOrWhiteSpace(raw)) return (raw, new JsonObject());
        try
        {
            var node = JsonNode.Parse(raw) as JsonObject
                ?? throw new DomainException("invalid_hooks_json", "Existing .agents/hooks.json must be a JSON object.");
            return (raw, node);
        }
        catch (DomainException) { throw; }
        catch { throw new DomainException("invalid_hooks_json", "Existing .agents/hooks.json is not valid JSON."); }
    }

    public static string BuildHookCommand(string stateDir, string? executablePath = null)
    {
        var exe = executablePath ?? Environment.ProcessPath ?? "AgyTools.exe";
        return $"\"{Path.GetFullPath(exe)}\" --state-dir \"{Path.GetFullPath(stateDir)}\" hook-stop";
    }

    public static bool IsInstalled(string? workspace)
    {
        if (string.IsNullOrWhiteSpace(workspace) || !Directory.Exists(workspace)) return false;
        try
        {
            var target = TargetPath(workspace);
            if (!File.Exists(target)) return false;
            var (_, doc) = ReadExisting(target);
            return doc.ContainsKey(AppConstants.HookName);
        }
        catch
        {
            return false;
        }
    }

    public static JsonObject PlanInstall(string workspace, string stateDir, string? executablePath = null)
    {
        var target = TargetPath(workspace);
        var (beforeRaw, doc) = ReadExisting(target);
        var proposed = (JsonObject)doc.DeepClone();
        proposed[AppConstants.HookName] = new JsonObject
        {
            ["enabled"] = true,
            ["Stop"] = new JsonArray
            {
                new JsonObject
                {
                    ["type"] = "command",
                    ["command"] = BuildHookCommand(stateDir, executablePath),
                    ["timeout"] = 10,
                },
            },
        };
        var afterRaw = proposed.ToJsonString(AtomicFiles.JsonIndented) + "\n";
        return new JsonObject
        {
            ["target"] = target,
            ["existed"] = File.Exists(target),
            ["already_installed"] = doc.ContainsKey(AppConstants.HookName),
            ["before"] = beforeRaw,
            ["after"] = afterRaw,
            ["proposed"] = proposed,
        };
    }

    public static JsonObject ApplyInstall(string workspace, string stateDir, string? executablePath = null)
    {
        var plan = PlanInstall(workspace, stateDir, executablePath);
        var target = plan["target"]!.GetValue<string>();
        string? backup = null;
        if (File.Exists(target))
        {
            backup = Path.Combine(Path.GetDirectoryName(target)!, $"hooks.json.agytools-backup-{DateTimeOffset.UtcNow:yyyyMMddTHHmmssZ}");
            File.Copy(target, backup, overwrite: true);
        }
        AtomicFiles.WriteTextAtomic(target, plan["after"]!.GetValue<string>());
        return new JsonObject
        {
            ["installed"] = true,
            ["target"] = target,
            ["backup"] = backup,
        };
    }

    public static JsonObject ApplyUninstall(string workspace)
    {
        var target = TargetPath(workspace);
        if (!File.Exists(target))
            return new JsonObject { ["removed"] = false, ["target"] = target, ["reason"] = "not_found" };
        var (_, doc) = ReadExisting(target);
        if (!doc.Remove(AppConstants.HookName))
            return new JsonObject { ["removed"] = false, ["target"] = target, ["reason"] = "not_installed" };
        if (doc.Count > 0)
            AtomicFiles.WriteTextAtomic(target, doc.ToJsonString(AtomicFiles.JsonIndented) + "\n");
        else
            File.Delete(target);
        return new JsonObject
        {
            ["removed"] = true,
            ["target"] = target,
            ["remaining_hooks"] = new JsonArray(doc.Select(kv => (JsonNode)JsonValue.Create(kv.Key)!).ToArray()),
        };
    }
}
