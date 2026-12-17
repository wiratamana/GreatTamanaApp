using System.Text.Json;
using Avalonia.Threading;
using GTA.Core;
using Microsoft.Web.WebView2.Core;

namespace GTA.App.Teams;

// Sign-in part of the meeting window.
//
// Problem: the embedded browser has its OWN cookies. The app's Teams login (used for chat / calendar) is not shared with it,
// so the first version joined as a guest ("Type your name"). Fix: the first time, the window opens the Teams web client,
// fills the Microsoft sign-in page with the SAME account the app already uses (Credentials / init.ini, AccountKind.Teams),
// and waits until Teams is open. The cookies stay in the web view profile, so the next meetings join already signed in
// (a small "signed_in.flag" file remembers this).
//
// Safety rules:
//   * The password is typed ONLY into pages whose host is exactly login.microsoftonline.com.
//   * At most 2 password submits and 4 e-mail submits. A wrong password is never retried in a loop (no account lock).
//     After the limit the page is left alone: the user can type by hand in the same window.
//   * Nothing secret is written to the log.
internal sealed partial class MeetingWindow
{
    private enum Stage { Join, SignIn }

    private static readonly string DataDir = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "GreatTamanaApp", "Teams", "WebView2");

    private static string FlagPath => Path.Combine(DataDir, "signed_in.flag");

    private const string TeamsStartUrl = "https://teams.microsoft.com/v2/";

    private Stage _stage = Stage.Join;
    private bool _signInTried;
    private AccountCredential? _cred;
    private int _emailSubmits, _passwordSubmits, _otherSubmits;
    private int _cooldownTicks;
    private DateTime _signInStarted;
    private DispatcherTimer? _loginTimer;
    private DispatcherTimer? _settleTimer;

    /// <summary>First step after the web view exists: join directly if we were signed in before, else sign in first.</summary>
    private void StartFlow()
    {
        if (File.Exists(FlagPath))
        {
            _stage = Stage.Join;
            Navigate();
        }
        else
        {
            BeginSignIn();
        }
    }

    private void BeginSignIn()
    {
        CoreWebView2? web = _host.Web;
        if (web == null) return;

        _signInTried = true;
        try
        {
            _cred ??= CredentialManager.Load(AccountKind.Teams);
            if (string.IsNullOrWhiteSpace(_cred.Id) || string.IsNullOrEmpty(_cred.Password))
                throw new InvalidOperationException("The Teams account has no id or password.");
        }
        catch (Exception ex)
        {
            SessionFileLogger.Log("[MEETING] no saved Teams account for auto sign-in: " + ex.Message);
            SetStatus("No saved Teams account. Joining without sign-in.", true);
            _stage = Stage.Join;
            Navigate();
            return;
        }

        try { if (File.Exists(FlagPath)) File.Delete(FlagPath); } catch { /* ignore */ }

        _stage = Stage.SignIn;
        _emailSubmits = _passwordSubmits = _otherSubmits = 0;
        _cooldownTicks = 0;
        _signInStarted = DateTime.UtcNow;
        SetStatus($"Signing in as {_cred.Id}…", false);
        SessionFileLogger.Log($"[MEETING] sign-in started for {_cred.Id}");

        _loginTimer ??= new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(1500) };
        _loginTimer.Tick -= OnLoginTick;
        _loginTimer.Tick += OnLoginTick;
        _loginTimer.Start();

        web.Navigate(TeamsStartUrl);
    }

    /// <summary>Called by the navigation-completed handler. Decides what comes next.</summary>
    private void OnPageLoaded(CoreWebView2 web)
    {
        string url = web.Source ?? "";
        Uri.TryCreate(url, UriKind.Absolute, out Uri? uri);
        string host = uri?.Host ?? "";

        if (_stage == Stage.SignIn)
        {
            if (IsTeamsHost(host))
            {
                // Teams page is open. Wait a few quiet seconds: a not-signed-in Teams page redirects to the login page by itself.
                _settleTimer ??= new DispatcherTimer { Interval = TimeSpan.FromSeconds(5) };
                _settleTimer.Stop();
                _settleTimer.Tick -= OnSettled;
                _settleTimer.Tick += OnSettled;
                _settleTimer.Start();
            }
            return;
        }

        // Stage.Join: a normal sign-in lands on the pre-join page. "light-meetings" is the GUEST page.
        if (url.Contains("light-meetings", StringComparison.OrdinalIgnoreCase))
        {
            try { if (File.Exists(FlagPath)) File.Delete(FlagPath); } catch { /* ignore */ }
            if (!_signInTried)
            {
                SessionFileLogger.Log("[MEETING] guest page shown -> signing in first");
                BeginSignIn();
            }
            else
            {
                SetStatus("Joined as a guest: sign-in did not work. You can click \"Sign in\" in the page.", true);
            }
        }
    }

    private void OnSettled(object? sender, EventArgs e)
    {
        _settleTimer?.Stop();
        if (_stage != Stage.SignIn) return;

        Uri.TryCreate(_host.Web?.Source ?? "", UriKind.Absolute, out Uri? uri);
        if (uri == null || !IsTeamsHost(uri.Host)) return; // still on a login page: the login timer continues

        SessionFileLogger.Log("[MEETING] sign-in finished (Teams is open)");
        FinishSignIn();
    }

    private void FinishSignIn()
    {
        _loginTimer?.Stop();
        _settleTimer?.Stop();
        try
        {
            Directory.CreateDirectory(DataDir);
            File.WriteAllText(FlagPath, DateTime.UtcNow.ToString("O"));
        }
        catch { /* ignore */ }
        _stage = Stage.Join;
        SetStatus("Opening the meeting…", false);
        Navigate();
    }

    private async void OnLoginTick(object? sender, EventArgs e)
    {
        CoreWebView2? web = _host.Web;
        if (_stage != Stage.SignIn || web == null)
        {
            _loginTimer?.Stop();
            return;
        }

        if (DateTime.UtcNow - _signInStarted > TimeSpan.FromSeconds(90))
        {
            _loginTimer?.Stop();
            SessionFileLogger.Log("[MEETING] sign-in took too long -> opening the meeting anyway");
            SetStatus("Sign-in did not finish. Please sign in by hand if the page asks.", true);
            _stage = Stage.Join;
            Navigate();
            return;
        }

        if (_cooldownTicks > 0)
        {
            _cooldownTicks--;
            return;
        }

        Uri.TryCreate(web.Source ?? "", UriKind.Absolute, out Uri? uri);
        if (uri == null || !uri.Host.Equals("login.microsoftonline.com", StringComparison.OrdinalIgnoreCase)) return;

        try
        {
            string script = BuildLoginScript(_cred!.Id, _cred.Password, _emailSubmits < 4, _passwordSubmits < 2, _otherSubmits < 3);
            string raw = await web.ExecuteScriptAsync(script);
            string result = raw.Trim('"');
            switch (result)
            {
                case "email": _emailSubmits++; _cooldownTicks = 2; break;
                case "password": _passwordSubmits++; _cooldownTicks = 3; break;
                case "kmsi":
                case "tile": _otherSubmits++; _cooldownTicks = 2; break;
                case "limit":
                    SetStatus("Automatic sign-in stopped (limit reached). Please sign in by hand in this window.", true);
                    _loginTimer?.Stop();
                    break;
            }
            if (result != "none") SessionFileLogger.Log($"[MEETING] sign-in step: {result} (email {_emailSubmits}, password {_passwordSubmits})");
        }
        catch (Exception ex)
        {
            SessionFileLogger.Log("[MEETING] sign-in step failed: " + ex.Message);
        }
    }

    /// <summary>JavaScript for the Microsoft sign-in page. Returns "email", "password", "kmsi", "tile", "limit" or "none".</summary>
    private static string BuildLoginScript(string email, string password, bool allowEmail, bool allowPassword, bool allowOther)
    {
        string e = JsonSerializer.Serialize(email);
        string p = JsonSerializer.Serialize(password);
        string flags = $"{(allowEmail ? "true" : "false")},{(allowPassword ? "true" : "false")},{(allowOther ? "true" : "false")}";
        return @"(function(email, pw, allowEmail, allowPw, allowOther){
  function vis(el){ return !!el && el.offsetParent !== null && !el.disabled; }
  function setVal(el, v){
    var d = Object.getOwnPropertyDescriptor(HTMLInputElement.prototype, 'value');
    d.set.call(el, v);
    el.dispatchEvent(new Event('input', {bubbles:true}));
    el.dispatchEvent(new Event('change', {bubbles:true}));
  }
  var next = document.querySelector('#idSIButton9') || document.querySelector('input[type=submit]');
  var pwd = document.querySelector('input[name=passwd]');
  var user = document.querySelector('input[name=loginfmt]');
  if (vis(pwd)) {
    if (!allowPw) return 'limit';
    setVal(pwd, pw);
    if (next) next.click();
    return 'password';
  }
  if (vis(user)) {
    if (!allowEmail) return 'limit';
    setVal(user, email);
    if (next) next.click();
    return 'email';
  }
  var tile = document.querySelector('[data-test-id=""' + email.toLowerCase() + '""]');
  if (vis(tile)) {
    if (!allowOther) return 'limit';
    tile.click();
    return 'tile';
  }
  var txt = document.body ? document.body.innerText : '';
  if (document.querySelector('#KmsiCheckboxField') || /Stay signed in|サインインの状態を維持/.test(txt)) {
    if (!allowOther) return 'limit';
    var yes = document.querySelector('#idSIButton9');
    if (yes) { yes.click(); return 'kmsi'; }
  }
  return 'none';
})(" + e + ", " + p + ", " + flags + ");";
    }

    private static bool IsTeamsHost(string host)
        => host.Equals("teams.microsoft.com", StringComparison.OrdinalIgnoreCase) ||
           host.Equals("teams.cloud.microsoft", StringComparison.OrdinalIgnoreCase) ||
           host.Equals("teams.live.com", StringComparison.OrdinalIgnoreCase);

    private void SetStatus(string text, bool warn)
    {
        _status.Text = text;
        _status.Foreground = warn ? TeamsTheme.Warn : TeamsTheme.Muted;
    }
}
