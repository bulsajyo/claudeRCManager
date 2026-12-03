namespace ClaudeRcManager;

/// <summary>
/// 폴더별로 PC 에 남아 있는 예전 대화를 보여 주고, 고른 대화를 `claude --resume` 으로 다시 여는 창.
/// 세션 ID 를 직접 찾아 입력하지 않아도 되게 하는 것이 목적.
/// </summary>
sealed class RecoverForm : Form
{
    readonly AppConfig _cfg;
    readonly ComboBox _folder = new() { DropDownStyle = ComboBoxStyle.DropDownList, Dock = DockStyle.Fill };
    readonly ListView _list = new()
    {
        Dock = DockStyle.Fill, View = View.Details, FullRowSelect = true, HideSelection = false, MultiSelect = true,
    };
    readonly CheckBox _rc = new() { Text = "터미널 실행 시 --remote-control", AutoSize = true, Checked = true };
    Action manage_Click = () => { };
    readonly Label _status = new() { AutoSize = true, ForeColor = SystemColors.GrayText, Margin = new Padding(16, 6, 0, 0) };
    int _loadSeq;

    /// <summary>[매니저에서 관리]를 눌렀을 때 고른 대화들과 그 폴더.</summary>
    public List<Transcripts.Item> Managed { get; } = new();
    public string? ManagedDirectory { get; private set; }

    public RecoverForm(AppConfig cfg, IEnumerable<string> directories, string? initialDirectory)
    {
        _cfg = cfg;
        Text = "세션 복구 — 예전 대화 이어서 실행";
        Font = new Font("Segoe UI", 9f);
        StartPosition = FormStartPosition.CenterParent;
        ClientSize = new Size(980, 460);
        MinimumSize = new Size(640, 300);
        ShowIcon = false;
        ShowInTaskbar = false;
        MinimizeBox = false;
        Padding = new Padding(10);

        _list.Columns.Add("제목", 300);
        _list.Columns.Add("마지막 요청", 320);
        _list.Columns.Add("마지막 활동", 120);
        _list.Columns.Add("크기", 70, HorizontalAlignment.Right);
        _list.Columns.Add("세션 ID", 250);
        _list.DoubleClick += (_, _) => manage_Click();

        var top = new TableLayoutPanel { Dock = DockStyle.Top, AutoSize = true, ColumnCount = 2, Padding = new Padding(0, 0, 0, 8) };
        top.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        top.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        top.Controls.Add(new Label { Text = "폴더", AutoSize = true, Anchor = AnchorStyles.Left, Margin = new Padding(0, 6, 8, 0) }, 0, 0);
        top.Controls.Add(_folder, 1, 0);

        var manage = new Button { Text = "매니저에서 관리 (창 없이 실행)", AutoSize = true };
        manage.Click += (_, _) =>
        {
            var sel = SelectedItems();
            if (sel.Count == 0 || _folder.SelectedItem is not string dir)
            {
                MessageBox.Show(this, "관리할 대화를 선택하세요.", Text, MessageBoxButtons.OK, MessageBoxIcon.Information);
                return;
            }
            Managed.AddRange(sel);
            ManagedDirectory = dir;
            DialogResult = DialogResult.OK;
        };
        manage_Click = manage.PerformClick;
        var resume = new Button { Text = "터미널에서 이어서 실행", AutoSize = true };
        var copy = new Button { Text = "세션 ID 복사", AutoSize = true };
        var close = new Button { Text = "닫기", AutoSize = true, DialogResult = DialogResult.Cancel };
        resume.Click += (_, _) => ResumeSelected();
        copy.Click += (_, _) =>
        {
            var ids = SelectedItems().Select(i => i.SessionId).ToList();
            if (ids.Count > 0) { try { Clipboard.SetText(string.Join(Environment.NewLine, ids)); } catch { } }
        };
        var bottom = new FlowLayoutPanel { Dock = DockStyle.Bottom, AutoSize = true, Padding = new Padding(0, 8, 0, 0) };
        bottom.Controls.Add(manage);
        bottom.Controls.Add(resume);
        bottom.Controls.Add(copy);
        bottom.Controls.Add(close);
        bottom.Controls.Add(_rc);
        _rc.Margin = new Padding(16, 6, 0, 0);
        bottom.Controls.Add(_status);

        Controls.Add(_list);
        Controls.Add(top);
        Controls.Add(bottom);
        AcceptButton = manage;
        CancelButton = close;
        ImeFix.Attach(this);

        foreach (var d in directories.Distinct(StringComparer.OrdinalIgnoreCase)) _folder.Items.Add(d);
        _folder.SelectedIndexChanged += (_, _) => LoadList();
        if (_folder.Items.Count > 0)
        {
            int idx = initialDirectory == null ? -1 : _folder.FindStringExact(initialDirectory);
            _folder.SelectedIndex = idx >= 0 ? idx : 0;
        }
        else _status.Text = "등록된 폴더가 없습니다.";
    }

    async void LoadList()
    {
        if (_folder.SelectedItem is not string dir) return;
        int seq = ++_loadSeq;
        _list.Items.Clear();
        _status.Text = "대화 기록을 읽는 중…";
        var items = await Task.Run(() => Transcripts.List(dir));
        if (IsDisposed || seq != _loadSeq) return;   // 그 사이 다른 폴더를 골랐으면 버린다

        _list.BeginUpdate();
        foreach (var it in items)
        {
            var row = new ListViewItem(new[]
            {
                it.Title, it.LastPrompt, it.LastActivity.ToString("yyyy-MM-dd HH:mm"), FormatSize(it.Size), it.SessionId,
            }) { Tag = it };
            _list.Items.Add(row);
        }
        _list.EndUpdate();
        _status.Text = items.Count == 0 ? "이 폴더에는 남아 있는 대화 기록이 없습니다." : $"대화 {items.Count}개 · 더블클릭하면 매니저 관리로 추가";
    }

    static string FormatSize(long bytes) =>
        bytes >= 1024 * 1024 ? $"{bytes / 1024.0 / 1024.0:0.#} MB" : $"{Math.Max(1, bytes / 1024)} KB";

    List<Transcripts.Item> SelectedItems() =>
        _list.SelectedItems.Cast<ListViewItem>().Select(i => i.Tag).OfType<Transcripts.Item>().ToList();

    void ResumeSelected()
    {
        if (_folder.SelectedItem is not string dir) return;
        var sel = SelectedItems();
        if (sel.Count == 0)
        {
            MessageBox.Show(this, "이어서 실행할 대화를 선택하세요.", Text, MessageBoxButtons.OK, MessageBoxIcon.Information);
            return;
        }
        if (sel.Count > 3 && MessageBox.Show(this, $"터미널 창 {sel.Count}개가 열립니다. 계속할까요?", Text,
                MessageBoxButtons.YesNo, MessageBoxIcon.Question) != DialogResult.Yes) return;

        foreach (var it in sel)
        {
            try { Transcripts.Resume(_cfg, dir, it.SessionId, _rc.Checked); }
            catch (Exception ex)
            {
                MessageBox.Show(this, "실행하지 못했습니다: " + ex.Message, Text, MessageBoxButtons.OK, MessageBoxIcon.Error);
                return;
            }
        }
        _status.Text = $"터미널 창 {sel.Count}개에서 실행했습니다.";
    }
}
