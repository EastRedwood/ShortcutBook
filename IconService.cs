using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace ShortcutBook;

/// <summary>바로가기 대상(또는 직접 지정한 파일)의 아이콘을 읽어 온다. 화면 배율에 맞춰 실제 픽셀 크기로 읽고 캐시한다.</summary>
internal static class IconService
{
    public static double Scale = 1.0;
    // 시작할 때 백그라운드 스레드가 미리 읽어 두므로 스레드에 안전한 사전을 쓴다 (읽은 그림은 Freeze 되어 있다)
    static readonly System.Collections.Concurrent.ConcurrentDictionary<string, ImageSource?> Cache = new();

    const int CacheLimit = 1500;

    // 같은 아이콘을 여러 스레드(시작 때 미리 읽기 · 화면 행)가 동시에 읽지 않도록, 읽는 중인 것은 한 번만 읽고 나머지는 그 결과를 기다린다
    static readonly System.Collections.Concurrent.ConcurrentDictionary<string, Lazy<ImageSource?>> Inflight = new();

    // 화면 행의 아이콘 읽기 대기열: 가장 최근에 요청된 것(= 지금 화면에 보이는 행)부터 처리하고, 디스크가 막히지 않게 동시에 3개까지만 읽는다
    static readonly Stack<Action> Pending = new();
    static int _workers;
    const int MaxWorkers = 3;

    public static void Enqueue(Action job)
    {
        lock (Pending)
        {
            Pending.Push(job);
            if (_workers >= MaxWorkers) return;
            _workers++;
        }
        ThreadPool.UnsafeQueueUserWorkItem(_ => RunQueue(), null);
    }

    static void RunQueue()
    {
        while (true)
        {
            Action job;
            lock (Pending)
            {
                if (Pending.Count == 0) { _workers--; return; }
                job = Pending.Pop();
            }
            try { job(); } catch (Exception ex) { Log.Write("아이콘 작업 실패: " + ex.Message); }
        }
    }

    /// <summary>파일·폴더 아이콘처럼 디스크를 읽어야 하는 항목이면 true (화면은 임시 아이콘을 먼저 보이고 백그라운드에서 읽는다). 웹 아이콘·대상 없음은 즉시 처리한다.</summary>
    public static bool NeedsBackground(ListItem it)
    {
        if (string.IsNullOrWhiteSpace(it.IconPath) && WebIcons.TryTarget(it.Target, out _, out _)) return false;
        if (!string.IsNullOrWhiteSpace(it.IconPath)) return true;
        var t = Launcher.Expand(it.Target); // 디스크를 읽지 않는 검사만 한다 (UI 스레드에서 불리므로)
        return t.Length > 0 && !Launcher.IsUrl(t);
    }

    public static void Clear() => Cache.Clear();

    [DllImport("user32.dll")] static extern uint GetDpiForSystem();

    /// <summary>창이 생기기 전(미리 읽기)에는 창의 배율을 모르므로 시스템 배율로 읽는다. 창이 생긴 뒤 배율이 다르면 MainWindow 가 다시 읽는다.</summary>
    public static void UseSystemScale()
    {
        try { Scale = GetDpiForSystem() / 96.0; } catch { }
    }

    /// <param name="cache">false 면 그림을 캐시에 남기지 않는다 (앱 선택 창처럼 한 번 보고 마는 수백 개의 아이콘이 상주 메모리에 남지 않게)</param>
    public static ImageSource? Get(ListItem it, int logicalSize, bool allowFetch = false, bool cache = true)
    {
        // 대상이 웹 주소이고 아이콘을 직접 지정하지 않았다면 그 사이트의 아이콘(파비콘)을 쓴다
        if (string.IsNullOrWhiteSpace(it.IconPath) && WebIcons.TryTarget(it.Target, out var origin, out var page))
            return WebIcon(it, origin, page, (int)Math.Ceiling(logicalSize * Scale), allowFetch);

        var src = ResolveSource(it);
        if (src.Length == 0) return null;
        int px = (int)Math.Ceiling(logicalSize * Scale);
        var key = src + "|" + px;
        if (Cache.TryGetValue(key, out var hit)) return hit;
        var lazy = Inflight.GetOrAdd(key, _ => new Lazy<ImageSource?>(() => Load(src, px), LazyThreadSafetyMode.ExecutionAndPublication));
        var img = lazy.Value;
        ((ICollection<KeyValuePair<string, Lazy<ImageSource?>>>)Inflight).Remove(new KeyValuePair<string, Lazy<ImageSource?>>(key, lazy));
        if (cache)
        {
            if (Cache.Count >= CacheLimit) Cache.Clear(); // 아이콘은 필요하면 다시 읽는다
            Cache[key] = img;
        }
        return img;
    }

    /// <summary>웹 주소 대상의 사이트 아이콘. 이미 받아 둔 것만 돌려주고 없으면 null (화면은 기본 웹 아이콘을 쓴다).
    /// 새로 받아 오는 것은 allowFetch 이고 설정이 켜져 있을 때뿐이다 (수정 창에서만 true 로 부른다).</summary>
    static ImageSource? WebIcon(ListItem it, Uri origin, Uri page, int px, bool allowFetch)
    {
        // 1) 항목 안에 저장된 아이콘  2) 이번 실행 중 받은 것
        var bytes = WebIcons.HasStored(it, origin.Host) ? WebIcons.StoredBytes(it) : null;
        bytes ??= WebIcons.Lookup(origin.Host);
        if (bytes != null)
        {
            try { var img = WebIcons.Decode(bytes, px); if (img != null) return img; }
            catch (Exception ex) { Log.Write("웹 아이콘 해석 실패 " + origin.Host + ": " + ex.Message); }
        }
        if (allowFetch && App.Settings.FetchWebIcons) WebIcons.Request(origin, page);
        return null;
    }

    public static string ResolveSource(ListItem it)
    {
        if (!string.IsNullOrWhiteSpace(it.IconPath)) return Launcher.Expand(it.IconPath);
        var t = Launcher.Expand(it.Target);
        if (t.Length == 0 || Launcher.IsUrl(t)) return "";
        if (Launcher.IsShellApp(t) || File.Exists(t) || Directory.Exists(t)) return t;
        // 경로 없이 적은 명령(notepad, control appwiz.cpl): 실제 파일의 아이콘을 쓴다. control 로 .cpl/.msc 를 여는 것은 그 파일의 아이콘을 쓴다.
        if (Launcher.TryResolveCommand(t, it.Arguments, out var exe, out var args))
        {
            if (Path.GetFileName(exe).Equals("control.exe", StringComparison.OrdinalIgnoreCase)
                || Path.GetFileName(exe).Equals("mmc.exe", StringComparison.OrdinalIgnoreCase))
            {
                var first = args.Split(' ', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault()?.Trim('"');
                if (!string.IsNullOrEmpty(first) && first.EndsWith(".cpl", StringComparison.OrdinalIgnoreCase) || first?.EndsWith(".msc", StringComparison.OrdinalIgnoreCase) == true)
                {
                    var f = Launcher.FindCommand(first!);
                    if (f != null) return f;
                }
            }
            return exe;
        }
        return t;
    }

    static (string path, int index, bool hasIndex) Split(string src)
    {
        int i = src.LastIndexOf(',');
        if (i > 1 && int.TryParse(src[(i + 1)..].Trim(), out int idx))
            return (src[..i].Trim().Trim('"'), idx, true);
        return (src, 0, false);
    }

    static ImageSource? Load(string src, int px)
    {
        try
        {
            if (Launcher.IsShellApp(src)) return ShellImage(src, px); // 앱(shell:AppsFolder\ID): 셸이 아이콘을 준다
            var (path, idx, hasIndex) = Split(src);
            var ext = Path.GetExtension(path).ToLowerInvariant();

            if (ext is ".png" or ".jpg" or ".jpeg" or ".bmp" or ".gif")
            {
                if (!File.Exists(path)) return null;
                var bi = new BitmapImage();
                bi.BeginInit();
                bi.UriSource = new Uri(path);
                bi.DecodePixelWidth = px;
                bi.CacheOption = BitmapCacheOption.OnLoad;
                bi.EndInit();
                bi.Freeze();
                return bi;
            }

            if (ext is ".ico" or ".exe" or ".dll" or ".icl" or ".cpl" || hasIndex)
            {
                var fromFile = ExtractIcon(path, idx, px);
                if (fromFile != null) return fromFile;
            }

            return ShellImage(path, px);
        }
        catch (Exception ex)
        {
            Log.Write("아이콘 읽기 실패 " + src + ": " + ex.Message);
            return null;
        }
    }

    static ImageSource? ExtractIcon(string path, int index, int px)
    {
        if (!File.Exists(path)) return null;
        var handles = new IntPtr[1];
        var ids = new uint[1];
        uint n = Native.PrivateExtractIcons(path, index, px, px, handles, ids, 1, 0);
        if (n == 0 || n == 0xFFFFFFFF || handles[0] == IntPtr.Zero) return null;
        try
        {
            var bs = Imaging.CreateBitmapSourceFromHIcon(handles[0], Int32Rect.Empty, BitmapSizeOptions.FromEmptyOptions());
            bs.Freeze();
            return bs;
        }
        finally { Native.DestroyIcon(handles[0]); }
    }

    /// <summary>탐색기가 보여 주는 것과 같은 아이콘 (폴더·문서·바로가기 포함)</summary>
    static ImageSource? ShellImage(string path, int px)
    {
        bool app = Launcher.IsShellApp(path);
        if (!app && !File.Exists(path) && !Directory.Exists(path)) return null;
        if (!app) path = Path.GetFullPath(path); // 셸은 역슬래시 경로만 받는다 (C:/x 형태는 실패)
        var iid = Native.IID_IShellItemImageFactory;
        Native.IShellItemImageFactory? factory = null;
        try
        {
            Native.SHCreateItemFromParsingName(path, IntPtr.Zero, ref iid, out factory);
            int hr = factory.GetImage(new Native.SIZE { cx = px, cy = px }, 0x4 /* 아이콘만 (미리보기 그림 제외) */, out var hbm);
            if (hr != 0 || hbm == IntPtr.Zero) return null;
            try
            {
                var bs = Imaging.CreateBitmapSourceFromHBitmap(hbm, IntPtr.Zero, Int32Rect.Empty, BitmapSizeOptions.FromEmptyOptions());
                bs.Freeze();
                return bs;
            }
            finally { Native.DeleteObject(hbm); }
        }
        finally
        {
            if (factory != null) Marshal.ReleaseComObject(factory);
        }
    }
}
