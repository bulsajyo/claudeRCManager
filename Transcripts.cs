using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace ClaudeRcManager;

/// <summary>
/// claude 가 PC 에 남겨 둔 대화 기록(~/.claude/projects/&lt;폴더&gt;/&lt;세션ID&gt;.jsonl)을 찾아
/// `claude --resume &lt;세션ID&gt;` 로 다시 이어 갈 수 있게 한다.
/// 재부팅 등으로 claude.ai 쪽 rc 환경이 사라져도 이 기록은 남아 있다.
/// </summary>
static class Transcripts
{
    public sealed record Item(string SessionId, string Title, string LastPrompt, DateTime LastActivity, long Size);

    static readonly Regex UuidRx = new("^[0-9a-fA-F]{8}(-[0-9a-fA-F]{4}){3}-[0-9a-fA-F]{12}$", RegexOptions.Compiled);

    /// <summary>파일이 수십 MB 까지 커지므로 앞뒤 일부만 읽어 제목과 마지막 요청을 뽑는다.</summary>
    const int ScanBytes = 512 * 1024;

    public static string ProjectDir(string directory) =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".claude", "projects",
            BridgePointers.Mangle(Path.GetFullPath(directory).TrimEnd('\\', '/')));

    public static List<Item> List(string directory)
    {
        var result = new List<Item>();
        string dir;
        try { dir = ProjectDir(directory); } catch { return result; }
        if (!Directory.Exists(dir)) return result;

        foreach (var file in Directory.GetFiles(dir, "*.jsonl"))
        {
            try
            {
                var id = Path.GetFileNameWithoutExtension(file);
                if (!UuidRx.IsMatch(id)) continue;
                var fi = new FileInfo(file);
                var item = Read(fi, id);
                if (item != null) result.Add(item);
            }
            catch { }
        }
        return result.OrderByDescending(i => i.LastActivity).ToList();
    }

    static Item? Read(FileInfo fi, string id)
    {
        string head, tail = "";
        using (var fs = new FileStream(fi.FullName, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
        {
            head = ReadChunk(fs, 0, ScanBytes);
            if (fs.Length > ScanBytes) tail = ReadChunk(fs, Math.Max(ScanBytes, fs.Length - ScanBytes), ScanBytes);
        }

        string title = "", firstPrompt = "", lastPrompt = "";
        bool hasConversation = false;

        void Scan(string chunk)
        {
            foreach (var line in chunk.Split('\n'))
            {
                if (line.Length < 2 || line[0] != '{') continue;
                try
                {
                    using var doc = JsonDocument.Parse(line);   // 잘린 줄은 여기서 걸러진다
                    var o = doc.RootElement;
                    switch (Str(o, "type"))
                    {
                        case "custom-title": if (Str(o, "customTitle") is { Length: > 0 } ct) title = ct; break;
                        case "ai-title": if (title.Length == 0 && Str(o, "aiTitle") is { Length: > 0 } at) title = at; break;
                        case "last-prompt": if (Str(o, "lastPrompt") is { Length: > 0 } lp) lastPrompt = lp; break;
                        case "assistant": hasConversation = true; break;
                        case "user":
                            hasConversation = true;
                            if (firstPrompt.Length == 0 && !(o.TryGetProperty("isSidechain", out var sc) && sc.ValueKind == JsonValueKind.True))
                            {
                                var text = UserText(o);
                                // <system-reminder> 같은 래퍼나, 압축 후 자동으로 붙는 이어가기 안내문은 제목으로 쓰지 않는다
                                if (text.Length > 0 && text[0] != '<' && !text.StartsWith("This session is being continued", StringComparison.Ordinal)) firstPrompt = text;
                            }
                            break;
                    }
                }
                catch { }
            }
        }
        Scan(head);
        Scan(tail);

        if (!hasConversation) return null;   // 대화가 없는 빈 껍데기 기록
        if (title.Length == 0) title = firstPrompt.Length > 0 ? firstPrompt : lastPrompt.Length > 0 ? lastPrompt : "(제목 없음)";
        return new Item(id, OneLine(title, 80), OneLine(lastPrompt, 120), fi.LastWriteTime, fi.Length);
    }

    static string ReadChunk(FileStream fs, long offset, int count)
    {
        fs.Seek(offset, SeekOrigin.Begin);
        var buf = new byte[count];
        int n = 0, r;
        while (n < count && (r = fs.Read(buf, n, count - n)) > 0) n += r;
        return Encoding.UTF8.GetString(buf, 0, n);
    }

    static string Str(JsonElement o, string name) =>
        o.ValueKind == JsonValueKind.Object && o.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() ?? "" : "";

    static string UserText(JsonElement o)
    {
        if (!o.TryGetProperty("message", out var m) || !m.TryGetProperty("content", out var c)) return "";
        if (c.ValueKind == JsonValueKind.String) return (c.GetString() ?? "").Trim();
        if (c.ValueKind == JsonValueKind.Array)
            foreach (var block in c.EnumerateArray())
                if (Str(block, "type") == "text" && Str(block, "text").Trim() is { Length: > 0 } t) return t;
        return "";
    }

    static string OneLine(string s, int max)
    {
        s = Regex.Replace(s, @"\s+", " ").Trim();
        return s.Length > max ? s[..max] + "…" : s;
    }

    public static bool IsSessionId(string s) => UuidRx.IsMatch(s ?? "");

    /// <param name="Name">세션 이름. UserNamed 가 true 면 사용자가 (Claude 앱 등에서) 직접 바꾼 이름이다.</param>
    /// <param name="Entrypoint">"cli" = 터미널/복구 세션, "sdk-cli" = rc 서버가 띄운 세션, "claude-desktop" = 데스크톱 앱.</param>
    public sealed record Live(int Pid, bool Busy, bool RemoteLinked, string SessionId = "", string Name = "",
        bool UserNamed = false, string Cwd = "", string Entrypoint = "");

    /// <summary>지금 실행 중인 모든 claude 세션.</summary>
    public static List<Live> AllLive()
    {
        var result = new List<Live>();
        try
        {
            var dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".claude", "sessions");
            if (!Directory.Exists(dir)) return result;
            foreach (var file in Directory.GetFiles(dir, "*.json"))
            {
                try
                {
                    string text;
                    using (var fs = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                    using (var sr = new StreamReader(fs, Encoding.UTF8)) text = sr.ReadToEnd();
                    using var doc = JsonDocument.Parse(text);
                    var o = doc.RootElement;
                    if (!o.TryGetProperty("pid", out var pv) || !pv.TryGetInt32(out int pid)) continue;
                    using var p = Process.GetProcessById(pid);   // 죽은 프로세스의 남은 파일이면 여기서 예외
                    if (p.HasExited || !p.ProcessName.Contains("claude", StringComparison.OrdinalIgnoreCase)) continue;
                    result.Add(new Live(pid, Str(o, "status") == "busy", Str(o, "bridgeSessionId").Length > 0,
                        Str(o, "sessionId"), Str(o, "name"), Str(o, "nameSource") == "user", Str(o, "cwd"), Str(o, "entrypoint")));
                }
                catch { }
            }
        }
        catch { }
        return result;
    }

    /// <summary>
    /// rc 서버가 이 폴더에서 돌리고 있는 세션들 가운데 사용자가 이름을 바꾼 것들의 이름.
    /// (자동으로 붙은 "폴더명-xx" 같은 이름은 보여 줄 가치가 없어 뺀다.)
    /// </summary>
    public static List<string> ServerSessionNames(string directory)
    {
        var dir = directory.TrimEnd('\\', '/');
        return AllLive()
            .Where(l => l.UserNamed && l.Name.Length > 0 && l.Entrypoint == "sdk-cli" &&
                        string.Equals(l.Cwd.TrimEnd('\\', '/'), dir, StringComparison.OrdinalIgnoreCase))
            .Select(l => l.Name).Distinct().OrderBy(n => n, StringComparer.CurrentCultureIgnoreCase).ToList();
    }

    /// <summary>
    /// 이 대화를 지금 열고 있는 claude 프로세스를 ~/.claude/sessions/&lt;pid&gt;.json 에서 찾는다.
    /// (claude 가 실행 중인 세션마다 상태 파일을 하나씩 둔다.)
    /// </summary>
    public static Live? FindLive(string sessionId)
    {
        return AllLive().FirstOrDefault(l => string.Equals(l.SessionId, sessionId, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>대화 기록에 남아 있는, 사용자가 마지막으로 붙인 이름(없으면 빈 문자열). 세션이 꺼져 있을 때 쓴다.</summary>
    public static string CustomTitle(string directory, string sessionId)
    {
        try
        {
            var file = Path.Combine(ProjectDir(directory), sessionId + ".jsonl");
            if (!File.Exists(file)) return "";
            string tail;
            using (var fs = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                tail = ReadChunk(fs, Math.Max(0, fs.Length - ScanBytes * 4), ScanBytes * 4);
            string title = "";
            foreach (var line in tail.Split('\n'))
            {
                if (!line.Contains("\"custom-title\"", StringComparison.Ordinal)) continue;
                try
                {
                    using var doc = JsonDocument.Parse(line);
                    if (Str(doc.RootElement, "type") == "custom-title" && Str(doc.RootElement, "customTitle") is { Length: > 0 } t) title = t;
                }
                catch { }
            }
            return title;
        }
        catch { return ""; }
    }

    /// <summary>새 콘솔 창에서 그 폴더의 claude 를 그냥 연다. 처음 쓰는 폴더의 "신뢰 확인" 화면을 사용자가 직접 수락할 수 있게 하기 위한 것.</summary>
    public static void OpenClaude(AppConfig cfg, string directory)
    {
        var exe = ClaudeLocator.Find(cfg);
        Process.Start(new ProcessStartInfo
        {
            FileName = Environment.GetEnvironmentVariable("ComSpec") ?? "cmd.exe",
            Arguments = $"/k \"\"{exe}\"\"",
            WorkingDirectory = directory,
            UseShellExecute = false,
            CreateNoWindow = false,
        })?.Dispose();
    }

    /// <summary>
    /// 새 콘솔 창에서 `claude --resume &lt;id&gt;` 를 실행한다. 오류가 나도 내용을 볼 수 있게 창은 닫지 않는다(cmd /k).
    /// 매니저와 별개의 창이므로 매니저를 꺼도 계속 돈다.
    /// </summary>
    public static void Resume(AppConfig cfg, string directory, string sessionId, bool remoteControl)
    {
        if (!UuidRx.IsMatch(sessionId)) throw new ArgumentException("세션 ID 형식이 아닙니다: " + sessionId);
        var exe = ClaudeLocator.Find(cfg);
        var cmd = $"\"{exe}\" --resume {sessionId}" + (remoteControl ? " --remote-control" : "");
        Process.Start(new ProcessStartInfo
        {
            FileName = Environment.GetEnvironmentVariable("ComSpec") ?? "cmd.exe",
            Arguments = $"/k \"{cmd}\"",     // cmd 는 바깥 따옴표 한 쌍을 벗겨 내고 실행한다
            WorkingDirectory = directory,
            UseShellExecute = false,
            CreateNoWindow = false,
        })?.Dispose();
    }
}
