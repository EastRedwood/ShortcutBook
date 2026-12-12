using System.ComponentModel;
using System.Diagnostics;
using System.Text.RegularExpressions;

namespace ShortcutBook;

/// <summary>바로가기 실행과 매뉴얼·웹 주소 열기</summary>
internal static partial class Launcher
{
    [GeneratedRegex(@"^[A-Za-z][A-Za-z0-9+.\-]+://")]
    private static partial Regex SchemeRegex();

    public static string Expand(string? s) => Environment.ExpandEnvironmentVariables((s ?? "").Trim().Trim('"').Trim());

    public static bool IsUrl(string s)
    {
        s = s.Trim();
        return SchemeRegex().IsMatch(s) || s.StartsWith("mailto:", StringComparison.OrdinalIgnoreCase)
            || s.StartsWith("www.", StringComparison.OrdinalIgnoreCase);
    }

    public static string NormalizeUrl(string s)
    {
        s = s.Trim();
        return s.StartsWith("www.", StringComparison.OrdinalIgnoreCase) ? "https://" + s : s;
    }

    /// <summary>설치된 앱(스토어 앱 포함)을 가리키는 대상. 탐색기의 shell:AppsFolder 주소 형식이다.</summary>
    public const string AppsFolderPrefix = @"shell:AppsFolder\";

    public static bool IsShellApp(string s) =>
        s.StartsWith(AppsFolderPrefix, StringComparison.OrdinalIgnoreCase) && s.Length > AppsFolderPrefix.Length;

    static readonly System.Collections.Concurrent.ConcurrentDictionary<string, string> CommandCache = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// 경로 없이 적은 명령을 실제 파일로 바꾼다. 대상이 "notepad"·"appwiz.cpl" 처럼 이름만 있거나 "control appwiz.cpl" 처럼
    /// 명령 뒤에 인수가 붙어 있어도 된다 (PATH·시스템 폴더·App Paths 에서 찾는다). 인수는 대상에서 떼어 낸 것 + 인수 칸의 것을 이어서 돌려준다.
    /// 이미 있는 파일·폴더 경로이거나 찾지 못하면 false.
    /// </summary>
    public static bool TryResolveCommand(string target, string? userArgs, out string path, out string args)
    {
        path = ""; args = userArgs ?? "";
        target = target.Trim();
        if (target.Length == 0 || File.Exists(target) || Directory.Exists(target)) return false;

        var found = FindCommand(target);
        if (found != null) { path = found; return true; }

        int sp = target.IndexOf(' ');
        if (sp > 0)
        {
            found = FindCommand(target[..sp]);
            if (found != null)
            {
                path = found;
                args = (target[(sp + 1)..].Trim() + " " + (userArgs ?? "")).Trim();
                return true;
            }
        }
        return false;
    }

    /// <summary>명령 이름 하나를 PATH 등에서 찾아 전체 경로로. 경로가 들어 있으면 그 파일만 본다.</summary>
    public static string? FindCommand(string name)
    {
        name = name.Trim().Trim('"');
        if (name.Length == 0) return null;
        if (CommandCache.TryGetValue(name, out var cached) && File.Exists(cached)) return cached;

        string? hit = null;
        if (name.IndexOfAny(new[] { '\\', '/', ':' }) >= 0)
        {
            if (File.Exists(name)) hit = Path.GetFullPath(name);
        }
        else
        {
            bool hasExt = Path.GetExtension(name).Length > 0;
            var exts = (Environment.GetEnvironmentVariable("PATHEXT") ?? ".COM;.EXE;.BAT;.CMD;.MSC;.CPL")
                .Split(';', StringSplitOptions.RemoveEmptyEntries);
            var dirs = new List<string> { Environment.SystemDirectory, Environment.GetFolderPath(Environment.SpecialFolder.Windows) };
            dirs.AddRange((Environment.GetEnvironmentVariable("PATH") ?? "").Split(';', StringSplitOptions.RemoveEmptyEntries).Select(d => d.Trim().Trim('"')));
            foreach (var d in dirs.Distinct(StringComparer.OrdinalIgnoreCase))
            {
                try
                {
                    if (!Directory.Exists(d)) continue;
                    if (hasExt) { var p = Path.Combine(d, name); if (File.Exists(p)) { hit = p; break; } }
                    foreach (var e in exts) { var p = Path.Combine(d, name + e); if (File.Exists(p)) { hit = p; break; } }
                    if (hit != null) break;
                }
                catch { }
            }
            hit ??= FindAppPath(hasExt ? name : name + ".exe");
        }
        if (hit != null) CommandCache[name] = hit;
        return hit;
    }

    /// <summary>실행 창(Win+R)이 쓰는 App Paths 등록에서 찾는다 (예: chrome, winword).</summary>
    static string? FindAppPath(string exeName)
    {
        foreach (var root in new[] { Microsoft.Win32.Registry.CurrentUser, Microsoft.Win32.Registry.LocalMachine })
        {
            try
            {
                using var k = root.OpenSubKey(@"SOFTWARE\Microsoft\Windows\CurrentVersion\App Paths\" + exeName);
                if (k?.GetValue(null) is string v)
                {
                    v = Expand(v);
                    if (File.Exists(v)) return v;
                }
            }
            catch { }
        }
        return null;
    }

    public static bool IsList(string path) =>
        path.EndsWith(AppInfo.Extension, StringComparison.OrdinalIgnoreCase);

    /// <summary>실행에 실패하면 사용자에게 보여 줄 문장을 돌려준다. 성공하거나 사용자가 취소했으면 null.</summary>
    public static string? Run(ListItem it, MainWindow? from = null)
    {
        var target = Expand(it.Target);
        if (target.Length == 0) return Loc.T("err_no_target");
        try
        {
            if (IsUrl(target)) { ShellOpen(NormalizeUrl(target)); return null; }

            if (IsShellApp(target)) { ShellOpen(target); return null; }

            if (IsList(target) && File.Exists(target))
            {
                App.Instance.OpenListFrom(from, target);
                return null;
            }

            bool isDir = Directory.Exists(target);
            string args = it.Arguments ?? "";
            if (!isDir && !File.Exists(target))
            {
                // "control appwiz.cpl"·"notepad" 처럼 경로 없이 적은 명령이면 실제 파일을 찾아 실행한다
                if (!TryResolveCommand(target, args, out var resolved, out var resolvedArgs)) return Loc.F("err_target_missing", target);
                target = resolved;
                args = resolvedArgs;
            }

            var psi = new ProcessStartInfo { UseShellExecute = true };
            psi.FileName = target;
            if (!isDir) psi.Arguments = args;

            var work = Expand(it.WorkDir);
            if (work.Length > 0 && Directory.Exists(work)) psi.WorkingDirectory = work;
            else if (!isDir) psi.WorkingDirectory = Path.GetDirectoryName(target) ?? "";

            psi.WindowStyle = it.WindowStyle switch
            {
                1 => ProcessWindowStyle.Minimized,
                2 => ProcessWindowStyle.Maximized,
                _ => ProcessWindowStyle.Normal,
            };
            if (it.RunAsAdmin && !isDir) psi.Verb = "runas";

            Process.Start(psi)?.Dispose();
            return null;
        }
        catch (Win32Exception ex) when (ex.NativeErrorCode == 1223)
        {
            return null; // 관리자 권한 요청을 사용자가 취소함
        }
        catch (Exception ex)
        {
            Log.Write("실행 실패 " + target + ": " + ex.Message);
            return Loc.F("err_run_failed", ex.Message);
        }
    }

    public static string? OpenManual(ListItem it)
    {
        var p = Expand(it.ManualPath);
        if (p.Length == 0) return null;
        try
        {
            if (IsUrl(p)) { ShellOpen(NormalizeUrl(p)); return null; }
            if (!File.Exists(p) && !Directory.Exists(p)) return Loc.F("err_target_missing", p);
            ShellOpen(p);
            return null;
        }
        catch (Win32Exception ex) when (ex.NativeErrorCode == 1223) { return null; } // "연결 프로그램 선택" 창 등을 사용자가 취소함: 오류가 아니다
        catch (Exception ex) { return Loc.F("err_run_failed", ex.Message); }
    }

    public static string? OpenWeb(ListItem it)
    {
        var u = (it.WebUrl ?? "").Trim();
        if (u.Length == 0) return null;
        try { ShellOpen(NormalizeUrl(u)); return null; }
        catch (Win32Exception ex) when (ex.NativeErrorCode == 1223) { return null; } // 사용자가 취소함
        catch (Exception ex) { return Loc.F("err_run_failed", ex.Message); }
    }

    public static void OpenLocation(ListItem it)
    {
        var t = Expand(it.Target);
        try
        {
            if (!File.Exists(t) && !Directory.Exists(t) && TryResolveCommand(t, "", out var resolved, out _)) t = resolved;
            if (File.Exists(t) || Directory.Exists(t))
                Process.Start(new ProcessStartInfo("explorer.exe", "/select,\"" + t + "\"") { UseShellExecute = true })?.Dispose();
        }
        catch (Exception ex) { Log.Write("위치 열기 실패: " + ex.Message); }
    }

    public static void ShellOpen(string what)
    {
        Process.Start(new ProcessStartInfo(what) { UseShellExecute = true })?.Dispose();
    }
}
