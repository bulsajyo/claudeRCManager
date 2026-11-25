using System.Diagnostics;
using System.Text;
using System.Text.RegularExpressions;

namespace ClaudeRcManager;

enum RunState { Stopped, Starting, Connected, Stopping, Waiting, Exited, External }

/// <summary>`claude remote-control` 프로세스 하나를 창 없이 띄우고, 감시하고, 죽으면 다시 살린다.</summary>
sealed class SessionRunner
{
    public SessionConfig Config { get; }
    readonly AppConfig _app;
    readonly JobObject _job;
    readonly object _lock = new();
    readonly object _logLock = new();

    Process? _proc;
    bool _stopRequested;
    CancellationTokenSource? _restartCts;
    int _failures;
    TaskCompletionSource _exited = new();
    string _activity = "";
    bool _remoteLinked;
    DateTime _lastProbe;
    Task? _stopTask;

    /// <summary>Ctrl+C 를 보낸 뒤 claude 가 세션 목록을 저장하고 스스로 끝나기를 기다리는 시간.</summary>
    const int GracefulStopMs = 20000;

    // 화면이 1초마다 다시 그려지므로, 직전 프레임에 있던 줄은 로그에 다시 쓰지 않는다.
    HashSet<string> _prevFrame = new();
    HashSet<string> _curFrame = new();
    string _lastErrLine = "";

    public RunState State { get; private set; } = RunState.Stopped;
    public int? Pid { get; private set; }
    public DateTime? StartedAt { get; private set; }
    public int? ExitCode { get; private set; }
    public string Capacity { get; private set; } = "";
    public string? SessionUrl { get; private set; }
    public string? EnvironmentUrl { get; private set; }
    public DateTime? RetryAt { get; private set; }
    public string LastError { get; private set; } = "";

    /// <summary>claude 가 "이 폴더는 아직 신뢰 확인을 안 했다"며 시작을 거부했다. 사용자가 터미널에서 한 번 수락해야 풀린다.</summary>
    public bool NeedsTrust { get; private set; }
    /// <summary>위 상황을 사용자에게 이미 물어봤는지 (UI 쪽에서 쓴다).</summary>
    public bool TrustPrompted { get; set; }
    const string TrustMessage = "폴더 신뢰 확인 필요 (우클릭 → 폴더 신뢰 확인)";

    public event Action? Changed;

    public SessionRunner(SessionConfig config, AppConfig app, JobObject job)
    {
        Config = config; _app = app; _job = job;
    }

    public string LogPath => Path.Combine(Store.LogDir, Config.Id + ".log");
    public bool IsRunning { get { lock (_lock) return _proc != null; } }
    /// <summary>실행 중이거나 재시작 대기 중 (= 사용자가 켜 둔 상태).</summary>
    public bool IsActive { get { lock (_lock) return _proc != null || State == RunState.Waiting; } }

    public string StatusText
    {
        get
        {
            lock (_lock)
            {
                if (Config.IsResume && State == RunState.Starting) return "시작 중…";
                if (Config.IsResume && State == RunState.Connected)
                    return $"실행 중 · {_activity} · " + (_remoteLinked ? "RC 연결됨" : "RC 연결 대기");
                return State switch
                {
                    RunState.Starting => "연결 중…",
                    RunState.Connected => Capacity.Length > 0 ? $"연결됨 · 세션 {Capacity}" : "연결됨",
                    RunState.Stopping => "종료 중… (세션 목록 저장)",
                    RunState.Waiting => $"재시작 대기 ({Math.Max(0, (int)Math.Ceiling(((RetryAt ?? DateTime.Now) - DateTime.Now).TotalSeconds))}초)"
                                        + (LastError.Length > 0 ? " · " + LastError : ""),
                    RunState.Exited => LastError.Length > 0 ? "실패 · " + LastError : $"종료됨 (코드 {ExitCode})",
                    RunState.External => "다른 곳에서 실행 중 (터미널)",
                    _ => "중지됨",
                };
            }
        }
    }

    public void Start()
    {
        lock (_lock)
        {
            if (_proc != null) return;
            _restartCts?.Cancel();
            _restartCts = null;
            _stopRequested = false;
            RetryAt = null;
            NeedsTrust = false;
            _trustAutoStarted = false;
            _lastErrLine = "";
            try
            {
                var psi = Config.IsResume ? BuildResumeStartInfo() : BuildStartInfo();
                RotateLog();
                var p = new Process { StartInfo = psi, EnableRaisingEvents = true };
                p.Exited += (_, _) => OnExited(p);
                lock (ConsoleCtrl.Gate) p.Start();   // Ctrl+C 무시 상태를 상속받지 않도록
                _exited = new TaskCompletionSource();
                _stopTask = null;
                _job.Add(p);
                _proc = p;
                Pid = p.Id;
                StartedAt = DateTime.Now;
                ExitCode = null;
                LastError = "";
                Capacity = "";
                SessionUrl = null;
                _prevFrame = new(); _curFrame = new(); _lastErrLine = "";
                State = RunState.Starting;
                _activity = ""; _remoteLinked = false; _lastProbe = DateTime.Now;
                if (Config.IsResume)
                {
                    // 대화형 세션은 진짜 콘솔이 필요해서 출력을 가로채지 않는다. 상태는 ProbeResume 이 따로 읽는다.
                    Log($"=== 시작 (PID {p.Id}) · {Config.Directory} · claude {psi.Arguments} (숨겨진 콘솔)");
                }
                else
                {
                    Log($"=== 시작 (PID {p.Id}) · {Config.Directory} · claude {string.Join(' ', BuildArgs())}");
                    _ = Task.Run(() => Pump(p.StandardOutput, false));
                    _ = Task.Run(() => Pump(p.StandardError, true));
                }
            }
            catch (Exception ex)
            {
                LastError = ex.Message;
                State = RunState.Exited;
                Pid = null;
                Log("=== 시작 실패: " + ex.Message);
                _failures++;
                if (_app.AutoRestart) ScheduleRestart();
            }
        }
        Changed?.Invoke();
    }

    public void Stop() => _ = StopAsync();

    /// <summary>
    /// 세션을 중지한다. Ctrl+C 로 정상 종료시켜 claude 가 "연결돼 있던 세션 전체"를 기록하게 하고
    /// (그래야 다음 시작 때 전부 다시 붙는다), 시간 안에 안 끝날 때만 강제 종료한다.
    /// </summary>
    public Task StopAsync()
    {
        Task task;
        lock (_lock)
        {
            _stopRequested = true;
            _restartCts?.Cancel();
            _restartCts = null;
            RetryAt = null;
            _failures = 0;
            if (_proc == null)
            {
                State = RunState.Stopped;
                LastError = "";
                task = Task.CompletedTask;
            }
            else if (_stopTask != null)
            {
                task = _stopTask;   // 이미 종료 중
            }
            else
            {
                var p = _proc;
                var exited = _exited.Task;
                int pid = Pid ?? 0;
                State = RunState.Stopping;
                Log("=== 중지 요청 (Ctrl+C)");
                task = _stopTask = Task.Run(() =>
                {
                    if (Config.IsResume)
                    {
                        // 대화형 세션은 저장할 세션 목록이 없고 대화 기록은 이미 파일에 있으므로 바로 끝낸다.
                        try { p.Kill(entireProcessTree: true); } catch { }
                        exited.Wait(5000);
                        return;
                    }
                    bool sent = false;
                    try { sent = pid > 0 && ConsoleCtrl.SendCtrlC(pid); } catch { }
                    if (sent && exited.Wait(GracefulStopMs)) return;
                    Log(sent ? "=== 정상 종료가 시간 안에 끝나지 않아 강제 종료" : "=== Ctrl+C 전달 실패, 강제 종료");
                    try { p.Kill(entireProcessTree: true); } catch { }
                    exited.Wait(5000);
                });
            }
        }
        Changed?.Invoke();
        return task;
    }

    public void MarkTakingOver()
    {
        lock (_lock) { if (_proc == null) { State = RunState.Stopping; LastError = ""; } }
        Changed?.Invoke();
    }

    public void MarkExternal()
    {
        lock (_lock) { if (_proc == null) State = RunState.External; }
        Changed?.Invoke();
    }

    void OnExited(Process p)
    {
        lock (_lock)
        {
            if (!ReferenceEquals(_proc, p)) return;
            try { ExitCode = p.ExitCode; } catch { ExitCode = null; }
            var ran = DateTime.Now - (StartedAt ?? DateTime.Now);
            try { p.Dispose(); } catch { }
            _proc = null;
            _exited.TrySetResult();
            Pid = null;
            Capacity = "";
            Log($"=== 종료 (코드 {ExitCode}, 실행 시간 {ran:d\\.hh\\:mm\\:ss})");

            if (_stopRequested || (Config.IsResume && ExitCode == 0))
            {
                // 복구 세션이 코드 0 으로 끝났다면 사용자가 /exit 등으로 직접 끝낸 것이므로 다시 띄우지 않는다.
                State = RunState.Stopped;
            }
            else
            {
                State = RunState.Exited;
                // 오래 돌다 죽었으면 일시적 문제로 보고 바로 재시도, 뜨자마자 죽으면 점점 간격을 늘린다.
                if (ran > TimeSpan.FromMinutes(1)) _failures = 0; else _failures++;
                if (NeedsTrust)
                    LastError = TrustMessage;            // 다시 띄워도 똑같이 거부되므로 재시작하지 않는다
                else
                {
                    // 뜨자마자 죽었으면 claude 가 마지막으로 남긴 오류를 상태 칸에 보여 준다
                    if (ran < TimeSpan.FromMinutes(1) && _lastErrLine.Length > 0)
                        LastError = _lastErrLine.Length > 160 ? _lastErrLine[..160] + "…" : _lastErrLine;
                    if (_app.AutoRestart) ScheduleRestart();
                }
            }
        }
        Changed?.Invoke();
    }

    // _lock 안에서만 호출
    void ScheduleRestart()
    {
        int delay = Math.Min(60, 5 * (1 << Math.Min(Math.Max(_failures - 1, 0), 4)));
        var cts = new CancellationTokenSource();
        _restartCts = cts;
        RetryAt = DateTime.Now.AddSeconds(delay);
        State = RunState.Waiting;
        Log($"=== {delay}초 뒤 자동 재시작");
        Task.Delay(TimeSpan.FromSeconds(delay), cts.Token).ContinueWith(t =>
        {
            if (t.IsCanceled) return;
            lock (_lock) { if (_stopRequested || State != RunState.Waiting) return; }
            Start();
        }, TaskScheduler.Default);
    }

    /// <summary>
    /// 복구 세션: 창을 숨긴 진짜 콘솔에서 대화형 claude 를 띄운다.
    /// (CreateNoWindow 와 달리 창이 "있지만 안 보이는" 상태라, 필요하면 나중에 꺼내 볼 수 있다.)
    /// </summary>
    ProcessStartInfo BuildResumeStartInfo()
    {
        if (!Directory.Exists(Config.Directory))
            throw new DirectoryNotFoundException("폴더 없음: " + Config.Directory);
        if (!Transcripts.IsSessionId(Config.ResumeId))
            throw new ArgumentException("세션 ID 형식이 아닙니다: " + Config.ResumeId);

        var args = $"--resume {Config.ResumeId} --remote-control";
        if (!string.IsNullOrWhiteSpace(Config.PermissionMode)) args += " --permission-mode " + Config.PermissionMode;
        return new ProcessStartInfo
        {
            FileName = ClaudeLocator.Find(_app),
            Arguments = args,
            WorkingDirectory = Config.Directory,
            UseShellExecute = true,
            WindowStyle = ProcessWindowStyle.Hidden,
        };
    }

    /// <summary>복구 세션의 상태(대기/작업 중, Remote Control 연결 여부)를 claude 의 상태 파일에서 읽는다. UI 타이머가 부른다.</summary>
    public void ProbeResume()
    {
        if (!Config.IsResume) return;
        lock (_lock)
        {
            if (_proc == null || State == RunState.Stopping || (DateTime.Now - _lastProbe).TotalSeconds < 3) return;
            _lastProbe = DateTime.Now;
        }
        var live = Transcripts.FindLive(Config.ResumeId);
        lock (_lock)
        {
            if (_proc == null || State == RunState.Stopping) return;
            if (live != null)
            {
                State = RunState.Connected;
                _activity = live.Busy ? "작업 중" : "대기 중";
                _remoteLinked = live.RemoteLinked;
            }
            else if (State == RunState.Starting && StartedAt is { } t && DateTime.Now - t > TimeSpan.FromSeconds(40))
            {
                // 상태 파일이 안 생겼다: 화면에서 뭔가 묻고 있을 수 있으니 콘솔을 열어 보라고 알린다.
                State = RunState.Connected;
                _activity = "상태 확인 불가 (콘솔 보기로 확인)";
            }
        }
    }

    DateTime _lastTrustProbe;
    bool _trustAutoStarted;

    /// <summary>
    /// 신뢰 확인이 안 돼 멈춰 있는 항목: 사용자가 터미널에서 수락했는지 주기적으로 보고, 수락됐으면 스스로 시작한다.
    /// UI 타이머가 부른다. 수락 기록이 있는데도 claude 가 또 거부하면 되풀이하지 않도록 자동 시작은 한 번만 한다.
    /// </summary>
    public void ProbeTrust()
    {
        lock (_lock)
        {
            if (!NeedsTrust || _trustAutoStarted || _proc != null || State != RunState.Exited) return;
            if ((DateTime.Now - _lastTrustProbe).TotalSeconds < 3) return;
            _lastTrustProbe = DateTime.Now;
        }
        if (!WorkspaceTrust.IsAccepted(Config.Directory)) return;
        Log("=== 폴더 신뢰가 확인되어 자동으로 시작");
        Start();
        lock (_lock) _trustAutoStarted = true;
    }

    DateTime _lastNameProbe;

    /// <summary>rc 서버 항목: 이 서버가 돌리는 세션 중 사용자가 Claude 앱에서 이름을 바꾼 것들 ("a, b").</summary>
    public string SessionNames { get; private set; } = "";

    /// <summary>
    /// Claude 앱에서 바꾼 세션 이름을 따라간다. UI 타이머가 부른다.
    /// 복구 세션은 Config.Name 자체를 그 이름으로 바꾸고(바뀌었으면 true → 호출한 쪽이 설정을 저장),
    /// rc 서버 항목은 SessionNames 만 채운다.
    /// </summary>
    public bool ProbeNames()
    {
        // 꺼져 있는 복구 세션은 대화 기록 파일을 읽어야 해서 더 드물게 확인한다
        bool running = IsRunning;
        if ((DateTime.Now - _lastNameProbe).TotalSeconds < (running ? 3 : 30)) return false;
        _lastNameProbe = DateTime.Now;

        if (!Config.IsResume)
        {
            SessionNames = running ? string.Join(", ", Transcripts.ServerSessionNames(Config.Directory)) : "";
            return false;
        }

        string name = "";
        if (Transcripts.FindLive(Config.ResumeId) is { UserNamed: true, Name.Length: > 0 } live) name = live.Name;
        else if (!running) name = Transcripts.CustomTitle(Config.Directory, Config.ResumeId);
        if (name.Length == 0 || name == Config.Name) return false;
        Config.Name = name;
        return true;
    }

    /// <summary>복구 세션의 숨겨진 콘솔 창을 보이게/숨기게 한다.</summary>
    public bool? ToggleConsole()
    {
        int pid;
        lock (_lock) { if (_proc == null || Pid is not int p) return null; pid = p; }
        return ConsoleCtrl.ToggleWindow(pid);
    }

    ProcessStartInfo BuildStartInfo()
    {
        if (!Directory.Exists(Config.Directory))
            throw new DirectoryNotFoundException("폴더 없음: " + Config.Directory);

        var exe = ClaudeLocator.Find(_app);
        var psi = new ProcessStartInfo
        {
            WorkingDirectory = Config.Directory,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,   // 닫지 않고 열어 둔다 (EOF 로 종료되지 않게)
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
        };
        if (exe.EndsWith(".cmd", StringComparison.OrdinalIgnoreCase) || exe.EndsWith(".bat", StringComparison.OrdinalIgnoreCase))
        {
            psi.FileName = Environment.GetEnvironmentVariable("ComSpec") ?? "cmd.exe";
            psi.ArgumentList.Add("/c");
            psi.ArgumentList.Add(exe);
        }
        else psi.FileName = exe;

        foreach (var a in BuildArgs()) psi.ArgumentList.Add(a);
        return psi;
    }

    List<string> BuildArgs()
    {
        var args = new List<string> { "remote-control" };
        if (!string.IsNullOrWhiteSpace(Config.Name)) { args.Add("--name"); args.Add(Config.Name.Trim()); }
        if (!string.IsNullOrWhiteSpace(Config.SpawnMode) && Config.SpawnMode != "same-dir") { args.Add("--spawn"); args.Add(Config.SpawnMode); }
        if (!string.IsNullOrWhiteSpace(Config.PermissionMode)) { args.Add("--permission-mode"); args.Add(Config.PermissionMode); }
        args.AddRange(SplitArgs(Config.ExtraArgs));
        return args;
    }

    static IEnumerable<string> SplitArgs(string s)
    {
        var sb = new StringBuilder();
        bool inQuote = false, has = false;
        foreach (char c in s ?? "")
        {
            if (c == '"') { inQuote = !inQuote; has = true; }
            else if (char.IsWhiteSpace(c) && !inQuote)
            {
                if (has) { yield return sb.ToString(); sb.Clear(); has = false; }
            }
            else { sb.Append(c); has = true; }
        }
        if (has) yield return sb.ToString();
    }

    // ---------- 출력 처리 ----------

    static readonly Regex CursorUp = new(@"\x1b\[\d*A", RegexOptions.Compiled);
    static readonly Regex Ansi = new(@"\x1b\][^\x07\x1b]*(?:\x07|\x1b\\)|\x1b\[[0-9;?]*[ -/]*[@-~]|\x1b[@-Z\\-_]|\r", RegexOptions.Compiled);
    static readonly Regex Url = new(@"https://claude\.ai/code[^\s\x07\x1b""']*", RegexOptions.Compiled);
    static readonly Regex CapacityRx = new(@"Capacity:\s*(\d+\s*/\s*\d+)", RegexOptions.Compiled);

    async Task Pump(StreamReader reader, bool isErr)
    {
        try
        {
            string? line;
            while ((line = await reader.ReadLineAsync().ConfigureAwait(false)) != null)
                HandleLine(line, isErr);
        }
        catch { }
    }

    void HandleLine(string raw, bool isErr)
    {
        bool changed = false;
        string? toLog = null;

        lock (_lock)
        {
            foreach (Match m in Url.Matches(raw))
            {
                var u = m.Value;
                if (u.Contains("/session_")) { if (SessionUrl != u) { SessionUrl = u; changed = true; } }
                else if (u.Contains("environment=")) { if (EnvironmentUrl != u) { EnvironmentUrl = u; changed = true; } }
            }

            bool newFrame = !isErr && CursorUp.IsMatch(raw);
            var text = Ansi.Replace(raw, "").TrimEnd();
            if (newFrame) { _prevFrame = _curFrame; _curFrame = new(); }
            if (text.Trim().Length == 0) return;

            if (isErr)
            {
                if (text != _lastErrLine) { _lastErrLine = text; toLog = "[stderr] " + text; }
                if (text.Contains("Workspace not trusted", StringComparison.OrdinalIgnoreCase) && !NeedsTrust)
                {
                    NeedsTrust = true;
                    changed = true;
                    if (State == RunState.Waiting)       // 오류 줄이 종료 처리보다 늦게 도착한 경우: 잡아 둔 재시작을 취소
                    {
                        _restartCts?.Cancel();
                        _restartCts = null;
                        RetryAt = null;
                        State = RunState.Exited;
                        LastError = TrustMessage;
                    }
                }
            }
            else
            {
                if (_curFrame.Add(text) && !_prevFrame.Contains(text)) toLog = text;

                if (_proc != null && State is RunState.Starting or RunState.Connected)
                {
                    if (text.Contains("Connecting", StringComparison.OrdinalIgnoreCase))
                    {
                        if (State != RunState.Starting) { State = RunState.Starting; changed = true; }
                    }
                    else if (text.Contains("Connected"))
                    {
                        if (State != RunState.Connected) { State = RunState.Connected; changed = true; }
                    }
                    var cm = CapacityRx.Match(text);
                    if (cm.Success)
                    {
                        var cap = cm.Groups[1].Value.Replace(" ", "");
                        if (cap != Capacity) { Capacity = cap; changed = true; }
                    }
                }
            }
        }

        if (toLog != null) Log(toLog);
        if (changed) Changed?.Invoke();
    }

    void Log(string line)
    {
        try
        {
            lock (_logLock)
            {
                Directory.CreateDirectory(Store.LogDir);
                File.AppendAllText(LogPath, $"{DateTime.Now:yyyy-MM-dd HH:mm:ss}  {line}{Environment.NewLine}", Encoding.UTF8);
            }
        }
        catch { }
    }

    void RotateLog()
    {
        try
        {
            lock (_logLock)
            {
                var fi = new FileInfo(LogPath);
                if (fi.Exists && fi.Length > 2 * 1024 * 1024) File.Move(LogPath, LogPath + ".old", true);
            }
        }
        catch { }
    }
}
