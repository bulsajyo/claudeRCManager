using System.Text.Json;

namespace ClaudeRcManager;

/// <summary>
/// claude 가 "이 폴더를 신뢰합니까?" 에 대한 사용자의 답을 기록해 두는 곳(~/.claude.json 의 projects)을 읽는다.
/// 읽기만 한다 — 수락 자체는 사용자가 claude 화면에서 직접 해야 한다.
/// </summary>
static class WorkspaceTrust
{
    /// <summary>이 폴더(또는 그 상위 폴더)를 사용자가 신뢰한다고 수락한 기록이 있으면 true. 파일을 못 읽으면 false.</summary>
    public static bool IsAccepted(string directory)
    {
        try
        {
            var file = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".claude.json");
            if (!File.Exists(file)) return false;
            byte[] bytes;
            using (var fs = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
            {
                bytes = new byte[fs.Length];
                int n = 0, r;
                while (n < bytes.Length && (r = fs.Read(bytes, n, bytes.Length - n)) > 0) n += r;
            }
            using var doc = JsonDocument.Parse(bytes);
            if (!doc.RootElement.TryGetProperty("projects", out var projects) || projects.ValueKind != JsonValueKind.Object) return false;

            // 같은 폴더가 "D:\x", "D:/x", "d:/x" 처럼 여러 표기로 들어 있으므로 표기를 맞춰서 비교한다
            var accepted = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var p in projects.EnumerateObject())
                if (p.Value.ValueKind == JsonValueKind.Object &&
                    p.Value.TryGetProperty("hasTrustDialogAccepted", out var v) && v.ValueKind == JsonValueKind.True)
                    accepted.Add(Normalize(p.Name));

            // 상위 폴더를 신뢰했으면 하위 폴더도 신뢰된 것으로 친다 (claude 와 같은 규칙)
            for (string? d = Path.GetFullPath(directory); !string.IsNullOrEmpty(d); d = Path.GetDirectoryName(d))
                if (accepted.Contains(Normalize(d))) return true;
        }
        catch { }
        return false;
    }

    static string Normalize(string path) => path.Replace('\\', '/').TrimEnd('/');
}
