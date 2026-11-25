using System.Security.Cryptography;
using System.Text;

namespace ClaudeRcManager;

static class Program
{
    [STAThread]
    static void Main(string[] args)
    {
        bool Has(string flag) => args.Any(a => a.Equals(flag, StringComparison.OrdinalIgnoreCase));

        // --list-sessions <폴더>: 그 폴더에 남아 있는 대화 기록을 출력하고 끝낸다 (세션 복구 창과 같은 목록).
        int li = Array.FindIndex(args, a => a.Equals("--list-sessions", StringComparison.OrdinalIgnoreCase));
        if (li >= 0 && li + 1 < args.Length)
        {
            using var w = new StreamWriter(Console.OpenStandardOutput(), new UTF8Encoding(false));
            foreach (var it in Transcripts.List(args[li + 1]))
                w.WriteLine($"{it.SessionId}\t{it.LastActivity:yyyy-MM-dd HH:mm}\t{it.Size}\t{it.Title}\t{it.LastPrompt}");
            return;
        }

        // --check-trust <폴더>: 그 폴더의 신뢰 수락 기록이 있는지 종료 코드로 알려 준다 (0 = 수락됨, 1 = 아님).
        int ti = Array.FindIndex(args, a => a.Equals("--check-trust", StringComparison.OrdinalIgnoreCase));
        if (ti >= 0 && ti + 1 < args.Length)
        {
            Environment.Exit(WorkspaceTrust.IsAccepted(args[ti + 1]) ? 0 : 1);
            return;
        }

        // 설정 폴더(CLAUDE_RC_MANAGER_HOME)가 다르면 별개의 인스턴스로 취급한다.
        string scope = "";
        if (Environment.GetEnvironmentVariable("CLAUDE_RC_MANAGER_HOME") is { Length: > 0 })
            scope = "." + Convert.ToHexString(SHA1.HashData(Encoding.UTF8.GetBytes(Store.Dir.ToLowerInvariant())))[..8];

        // 한 번만 실행: 이미 떠 있으면 그 창을 앞으로 가져오고 끝낸다.
        using var mutex = new Mutex(true, "ClaudeRcManager.Singleton" + scope, out bool isFirst);
        using var showSignal = new EventWaitHandle(false, EventResetMode.AutoReset, "ClaudeRcManager.Show" + scope);
        using var exitSignal = new EventWaitHandle(false, EventResetMode.AutoReset, "ClaudeRcManager.Exit" + scope);

        if (!isFirst)
        {
            if (Has("--exit"))
            {
                // 실행 중인 매니저에게 "세션들을 정상 종료하고 끝내라"고 알리고, 끝날 때까지 기다린다.
                exitSignal.Set();
                try { mutex.WaitOne(60000); } catch (AbandonedMutexException) { }
            }
            else showSignal.Set();
            return;
        }
        if (Has("--exit")) return;   // 떠 있는 매니저가 없음

        // 매니저가 다른 claude 세션(터미널) 안에서 실행됐다면, "나는 그 세션의 자식"이라는 표식이
        // 우리가 띄우는 claude 에게까지 전해져 대화 기록 저장이 꺼지는 등 오동작한다. 표식만 지운다.
        foreach (var name in new[] { "CLAUDECODE", "CLAUDE_PID", "CLAUDE_CODE_CHILD_SESSION", "CLAUDE_CODE_CHILD_NOTES_DIR",
                     "CLAUDE_CODE_SESSION_ID", "CLAUDE_CODE_HOST_SESSION_ID", "CLAUDE_CODE_ENTRYPOINT",
                     "CLAUDE_CODE_MESSAGING_SOCKET", "CLAUDE_CODE_MESSAGING_TOKEN" })
            Environment.SetEnvironmentVariable(name, null);

        ApplicationConfiguration.Initialize();
        var form = new MainForm(Has("--minimized"));

        new Thread(() =>
        {
            var handles = new WaitHandle[] { showSignal, exitSignal };
            while (true)
            {
                int which = WaitHandle.WaitAny(handles);
                try { form.BeginInvoke(which == 0 ? form.ShowFromTray : form.ExitNow); } catch { }
            }
        }) { IsBackground = true }.Start();

        Application.Run(form);
    }
}
