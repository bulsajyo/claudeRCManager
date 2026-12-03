using System.Runtime.InteropServices;

namespace ClaudeRcManager;

/// <summary>
/// 한글 입력기의 "전자(全角)" 모드를 끈다.
///
/// 전자 모드가 켜지면 영문·숫자·특수문자가 ａｂｃ－１ 처럼 넓은 글자로 입력돼 폴더 경로나 세션 이름이 망가진다.
/// 이 모드는 Alt+= 로 실수로 켜지기도 하고, WinForms 가 입력기 상태를 컨트롤 사이에 물려주는 과정에서
/// 한번 켜지면 창을 새로 열어도 계속 따라다닌다. 이 프로그램에는 전자 입력이 필요한 곳이 없으므로
/// 창이 뜰 때와 입력 칸에 들어갈 때마다 꺼 주고, 입력 중에 전환 단축키(Alt+=)로 켜져도 곧바로 되돌린다.
/// 그래서 이 프로그램 안에서는 전환 단축키가 사실상 동작하지 않는다. 한/영 상태는 건드리지 않는다.
/// </summary>
static class ImeFix
{
    [DllImport("imm32.dll")] static extern IntPtr ImmGetContext(IntPtr hWnd);
    [DllImport("imm32.dll")] static extern bool ImmReleaseContext(IntPtr hWnd, IntPtr hIMC);
    [DllImport("imm32.dll")] static extern bool ImmGetConversionStatus(IntPtr hIMC, out int conversion, out int sentence);
    [DllImport("imm32.dll")] static extern bool ImmSetConversionStatus(IntPtr hIMC, int conversion, int sentence);

    const int IME_CMODE_FULLSHAPE = 0x8;

    /// <summary>이 창과 그 안의 입력 칸들에 적용한다. 생성자에서 컨트롤을 다 붙인 뒤에 한 번 부르면 된다.</summary>
    public static void Attach(Form form)
    {
        form.Shown += (_, _) => ClearFullShape(form);
        form.Activated += (_, _) => ClearFullShape(form.ActiveControl ?? form);
        Hook(form);
    }

    static void Hook(Control parent)
    {
        foreach (Control c in parent.Controls)
        {
            if (c is TextBoxBase or ComboBox)
            {
                c.Enter += (_, _) => ClearFullShape(c);
                _ = new Watcher(c);
            }
            if (c.HasChildren) Hook(c);
        }
    }

    /// <summary>
    /// 입력 칸이 받는 "입력기 변환 모드가 바뀌었다" 알림을 지켜보다가 전자 모드가 켜지면 바로 끈다.
    /// (입력기가 Alt+= 를 프로그램보다 먼저 가로채므로 키 자체를 막을 수는 없고, 켜진 직후에 되돌리는 방식이다.)
    /// </summary>
    sealed class Watcher : NativeWindow
    {
        const int WM_IME_NOTIFY = 0x0282, IMN_SETCONVERSIONMODE = 0x0006;
        readonly Control _control;

        public Watcher(Control control)
        {
            _control = control;
            if (control.IsHandleCreated) AssignHandle(control.Handle);
            control.HandleCreated += (_, _) => AssignHandle(control.Handle);
            control.HandleDestroyed += (_, _) => ReleaseHandle();
        }

        protected override void WndProc(ref Message m)
        {
            base.WndProc(ref m);
            if (m.Msg == WM_IME_NOTIFY && (int)m.WParam == IMN_SETCONVERSIONMODE)
            {
                // 알림을 처리하는 도중에 다시 모드를 바꾸지 않도록 한 박자 늦춰서 끈다
                try { _control.BeginInvoke(() => ClearFullShape(_control)); } catch { }
            }
        }
    }

    public static void ClearFullShape(Control control)
    {
        try
        {
            if (!control.IsHandleCreated) return;
            var hwnd = control.Handle;
            var imc = ImmGetContext(hwnd);
            if (imc == IntPtr.Zero) return;
            try
            {
                if (ImmGetConversionStatus(imc, out int conv, out int sentence) && (conv & IME_CMODE_FULLSHAPE) != 0)
                    ImmSetConversionStatus(imc, conv & ~IME_CMODE_FULLSHAPE, sentence);
            }
            finally { ImmReleaseContext(hwnd, imc); }
        }
        catch { }
    }
}
