using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Windows.Media;

namespace ShortcutBook;

public enum SortMode { Custom, NameAsc, NameDesc }

/// <summary>목록의 한 줄. 윈도우 바로가기처럼 대상·인수·시작 위치·실행 방식을 갖고, 설명과 추가 옵션(매뉴얼·웹 주소·메모)이 붙는다.</summary>
public sealed class ListItem
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string Name { get; set; } = "";
    public string Description { get; set; } = "";
    /// <summary>실행 파일 · 문서 · 폴더 · 웹 주소 · 다른 목록(.sbook) 경로</summary>
    public string Target { get; set; } = "";
    public string Arguments { get; set; } = "";
    public string WorkDir { get; set; } = "";
    /// <summary>아이콘을 직접 지정할 때 (경로 또는 "경로,번호"). 비우면 대상의 아이콘.</summary>
    public string IconPath { get; set; } = "";
    /// <summary>0 보통 · 1 최소화 · 2 최대화</summary>
    public int WindowStyle { get; set; }
    public bool RunAsAdmin { get; set; }
    public string ManualPath { get; set; } = "";
    public string WebUrl { get; set; } = "";
    public string Memo { get; set; } = "";

    /// <summary>대상이 웹 주소일 때 받아 둔 사이트 아이콘 (작은 PNG 를 Base64 글자로). 목록 파일 안에 함께 저장되어 파일을 옮기거나 지우면 같이 움직인다.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? WebIcon { get; set; }

    /// <summary>WebIcon 을 받은 사이트의 호스트. 대상 주소의 사이트가 바뀌면 옛 아이콘은 쓰지 않는다.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? WebIconHost { get; set; }

    public ListItem Clone() => (ListItem)MemberwiseClone();

    public void CopyFrom(ListItem o)
    {
        Name = o.Name; Description = o.Description; Target = o.Target; Arguments = o.Arguments;
        WorkDir = o.WorkDir; IconPath = o.IconPath; WindowStyle = o.WindowStyle;
        RunAsAdmin = o.RunAsAdmin; ManualPath = o.ManualPath; WebUrl = o.WebUrl; Memo = o.Memo;
        WebIcon = o.WebIcon; WebIconHost = o.WebIconHost;
    }
}

/// <summary>.sbook 파일 하나. 빈 파일(탐색기 "새로 만들기"가 만든 0바이트)도 빈 목록으로 읽는다.</summary>
public sealed class ListDocument
{
    public int Version { get; set; } = 1;
    [JsonConverter(typeof(JsonStringEnumConverter))]
    public SortMode Sort { get; set; } = SortMode.Custom;
    public List<ListItem> Items { get; set; } = new();

    static readonly JsonSerializerOptions Opt = new()
    {
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        PropertyNameCaseInsensitive = true,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
    };

    /// <summary>이 문서를 읽을 때 파일 내용의 지문 (SHA-256). 밖에서 바뀐 파일을 감지하는 데 쓴다.</summary>
    [JsonIgnore]
    public string LoadedHash { get; private set; } = "";

    public static ListDocument Load(string path)
    {
        var bytes = File.ReadAllBytes(path);
        var hash = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(bytes));
        var text = Encoding.UTF8.GetString(bytes);
        if (text.Length > 0 && text[0] == (char)0xFEFF) text = text[1..]; // BOM (ReadAllText 가 하던 것)
        var doc = string.IsNullOrWhiteSpace(text) ? new ListDocument() : JsonSerializer.Deserialize<ListDocument>(text, Opt) ?? new ListDocument();
        doc.LoadedHash = hash;
        return doc;
    }

    /// <summary>저장하고, 쓴 파일 내용의 지문(SHA-256)을 돌려준다.</summary>
    public string Save(string path)
    {
        var bytes = new UTF8Encoding(false).GetBytes(JsonSerializer.Serialize(this, Opt));
        var tmp = path + ".tmp";
        File.WriteAllBytes(tmp, bytes);
        if (File.Exists(path)) File.Replace(tmp, path, null);
        else File.Move(tmp, path);
        return Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(bytes));
    }
}

/// <summary>화면에 보이는 한 줄. 아이콘은 보일 때 처음 읽는다.</summary>
public sealed class ItemVM : INotifyPropertyChanged
{
    public event PropertyChangedEventHandler? PropertyChanged;
    void Raise([CallerMemberName] string? n = null) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(n));

    public ListItem Item { get; }
    public ItemVM(ListItem item) { Item = item; }

    ImageSource? _icon;
    bool _iconLoaded;
    bool _missing;
    int _iconSize;

    public string Name => Item.Name;
    public string Description => Item.Description;
    public bool HasDescription => !string.IsNullOrWhiteSpace(Item.Description);
    public bool HasManual => !string.IsNullOrWhiteSpace(Item.ManualPath);
    public bool HasWeb => !string.IsNullOrWhiteSpace(Item.WebUrl);
    public bool HasMemo => !string.IsNullOrWhiteSpace(Item.Memo);

    public string ManualTip => Loc.T("tip_manual") + "\n" + Item.ManualPath;
    public string WebTip => Loc.T("tip_web") + "\n" + Item.WebUrl;
    public string MemoTip
    {
        get
        {
            var m = Item.Memo.Trim();
            return Loc.T("tip_memo") + "\n" + (m.Length > 200 ? m[..200] + "…" : m);
        }
    }

    public bool Missing { get { EnsureIcon(); return _missing; } }

    public ImageSource? Icon { get { EnsureIcon(); return _icon; } }

    /// <summary>아이콘이 오기 전(또는 아이콘이 없을 때) 보이는 임시 그림. 폴더인지는 백그라운드에서 확인한 뒤 바뀐다.</summary>
    public string FallbackGlyph { get { EnsureIcon(); return _glyph ?? G.File; } }

    string? _glyph;
    int _gen;

    public bool HasIcon { get { EnsureIcon(); return _icon != null; } }

    /// <summary>웹 주소 대상의 사이트 아이콘을 받아 오는 중이면 그 자리에 불러오는 중 표시를 보인다.</summary>
    public bool IsLoadingIcon { get { EnsureIcon(); return _icon == null && string.IsNullOrWhiteSpace(Item.IconPath) && WebIcons.IsPending(Item.Target); } }

    void EnsureIcon()
    {
        int size = App.IconLogicalSize;
        if (_iconLoaded && _iconSize == size) return;
        _iconLoaded = true;
        _iconSize = size;
        var t = Launcher.Expand(Item.Target);
        bool isUrl = Launcher.IsUrl(t);
        if (isUrl) _glyph = G.Globe;
        else if (_glyph == null || _glyph == G.Globe) _glyph = G.File;

        var item = Item;
        if (!IconService.NeedsBackground(item))
        {
            // 웹 주소·대상 없음: 디스크를 읽지 않으므로 바로 처리한다
            _gen++;
            _missing = false;
            _icon = IconService.Get(item, size);
            return;
        }

        // 디스크를 읽어야 하는 항목: 지금은 임시 그림으로 두고, 백그라운드에서 읽는 대로 이 줄만 갱신한다
        int gen = ++_gen;
        IconService.Enqueue(() =>
        {
            bool missing = false;
            string? glyph = null;
            if (t.Length > 0 && !isUrl && !Launcher.IsShellApp(t))
            {
                bool file = File.Exists(t);
                bool dir = !file && Directory.Exists(t);
                missing = !file && !dir && !Launcher.TryResolveCommand(t, item.Arguments, out _, out _); // 경로 없이 적은 명령(control appwiz.cpl)은 있는 것으로 본다
                if (dir) glyph = G.Folder;
            }
            var img = IconService.Get(item, size);
            try
            {
                System.Windows.Application.Current?.Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Background, new Action(() =>
                {
                    if (gen != _gen) return; // 그 사이 다시 읽도록 바뀐 줄의 옛 결과는 버린다
                    _icon = img;
                    _missing = missing;
                    if (glyph != null) _glyph = glyph;
                    Raise(string.Empty);
                }));
            }
            catch { }
        });
    }

    int _dropMark;
    /// <summary>끌어 순서를 바꿀 때 이 줄 위(1)·아래(2)에 놓일 자리를 표시한다.</summary>
    public int DropMark { get => _dropMark; set { if (_dropMark != value) { _dropMark = value; Raise(); } } }

    bool _canReorder;
    public bool CanReorder { get => _canReorder; set { if (_canReorder != value) { _canReorder = value; Raise(); } } }

    /// <summary>내용이 바뀌었거나 크기 설정이 바뀌었을 때 화면 값을 다시 읽게 한다.</summary>
    public void Refresh()
    {
        _iconLoaded = false;
        Raise(string.Empty);
    }
}

/// <summary>Segoe MDL2 Assets 글리프</summary>
public static class G
{
    public const string Add = "";
    public const string Settings = "";
    public const string Sort = "";
    public const string Globe = "";
    public const string Manual = "";
    public const string Memo = "";
    public const string Clear = "";
    public const string Folder = "";
    public const string File = "";
}

public sealed class NameComparer : System.Collections.IComparer
{
    readonly bool _desc;
    public NameComparer(bool desc) { _desc = desc; }

    public int Compare(object? x, object? y)
    {
        var a = (x as ItemVM)?.Name ?? "";
        var b = (y as ItemVM)?.Name ?? "";
        int c = StringComparer.OrdinalIgnoreCase.Compare(a, b);
        return _desc ? -c : c;
    }
}
