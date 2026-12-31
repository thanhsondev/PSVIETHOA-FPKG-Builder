using System.Collections;
using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Media.Fonts;
using Avalonia.Platform;
using PsViethoa.FpkgBuilder.App.Services;

namespace PsViethoa.FpkgBuilder.App.Controls.Ios;

/// <summary>
/// Phông San Francisco thật trên macOS. Các độ đậm cần dùng được tính trong bộ nhớ từ chính tệp phông của máy đang chạy (<see cref="FontInstancer"/>); không kèm theo ứng dụng, không ghi ra đĩa. Máy khác, tệp khác lạ, hay tính chưa kịp thì cứ dùng Inter,
/// không báo gì.
/// <para>Gọi <see cref="Start"/> càng sớm càng tốt (đầu Main), và <see cref="Apply"/> ngay trước khi tạo cửa sổ đầu tiên.</para>
/// </summary>
public static class SystemFont
{
    private const string Path = "/System/Library/Fonts/SFNS.ttf";

    /// <summary>
    /// Các phông cần tính: họ, độ đậm danh nghĩa, độ đậm của nét, cỡ quang học (trục opsz, nhỏ nhất 17), cỡ hiển thị để lấy khoảng cách chữ của CoreText.
    /// <para>
    /// Độ đậm của nét được chọn sao cho lượng mực bằng trình duyệt (PSVIETHOA_GALLERY_STEPS=ink): Skia trên macOS tô chữ dày hơn chừng 88 đơn vị. Riêng 550 ở cỡ 14 thì trình duyệt lại tô đậm thêm, nên có một phông riêng mang số 560.
    /// </para>
    /// </summary>
    private static readonly (string Family, int Weight, double Ink, double Optical, double Size)[] Wanted =
    [
        ("IosText", 400, 310, 17, 14), ("IosText", 500, 412, 17, 14), ("IosText", 550, 464, 17, 13), ("IosText", 560, 716, 17, 14), ("IosText", 600, 512, 17, 14), ("IosText", 700, 610, 17, 14),
        ("IosTitle", 600, 520, 28, 30), ("IosTitle", 700, 619, 28, 30), ("IosBig", 300, 248, 48, 48),
    ];

    private static Task<List<(string Family, int Weight, byte[] Data)>?>? _work;

    /// <summary>Đang dùng phông hệ thống.</summary>
    public static bool IsUsed { get; private set; }

    /// <summary>Bắt đầu tính ở nền.</summary>
    public static void Start()
    {
        if (_work == null && OperatingSystem.IsMacOS() && Environment.GetEnvironmentVariable("PSVIETHOA_SYSTEM_FONT") != "0")
        {
            _work = Task.Run(Compute);
        }
    }

    private static List<(string, int, byte[])>? Compute()
    {
        try
        {
            var clock = Stopwatch.StartNew();
            if (!File.Exists(Path))
            {
                return null;
            }

            var font = new FontInstancer(File.ReadAllBytes(Path));
            var made = Wanted.AsParallel().AsOrdered().Select(w => (w.Family, w.Weight, font.Create(w.Family, w.Weight, w.Ink, w.Optical, font.Tracking(w.Size)))).ToList();
            DebugLog.Write($"SystemFont: {made.Count} cuts in {clock.ElapsedMilliseconds} ms");
            return made;
        }
        catch (Exception ex)
        {
            DebugLog.Write("SystemFont: " + ex.GetBaseException().Message);
            return null;
        }
    }

    /// <summary>
    /// Đổi IosFont, IosFontTitle, IosFontBig và khoảng cách chữ sang phông hệ thống nếu đã tính xong; chờ tối đa <paramref name="patience"/>. Trả về false = tiếp tục dùng Inter trong lần chạy này.
    /// </summary>
    public static bool Apply(Application app, TimeSpan patience)
    {
        try
        {
            if (_work == null || !_work.Wait(patience) || _work.Result is not { } made)
            {
                return false;
            }

            var collection = new Collection(made);
            FontManager.Current.AddFontCollection(collection);
            if (!collection.IsComplete)
            {
                FontManager.Current.RemoveFontCollection(collection.Key);
                return false;
            }

            FontFamily Family(string name) => new($"{Collection.Address}#{name}");
            app.Resources["IosFont"] = Family("IosText");
            app.Resources["IosFontTitle"] = Family("IosTitle");
            app.Resources["IosFontBig"] = Family("IosBig");

            // Khoảng cách chữ của bản mẫu (phần của CoreText đã nằm sẵn trong bề rộng của chữ).
            app.Resources["IosTrackBody14"] = -0.006 * 14;
            app.Resources["IosTrackStrong14"] = -0.006 * 14;
            app.Resources["IosTrackTitle30"] = -0.022 * 30;
            app.Resources["IosTrackBig36"] = -0.035 * 36;
            app.Resources["IosTrackBig40"] = -0.035 * 40;
            app.Resources["IosTrackBig58"] = -0.035 * 58;
            return IsUsed = true;
        }
        catch (Exception ex)
        {
            DebugLog.Write("SystemFont: " + ex.GetBaseException().Message);
            return false;
        }
        finally
        {
            _work = null;
        }
    }

    /// <summary>Phòng trưng bày: các phông thử ở nhiều độ đậm, để chọn số đo khớp với trình duyệt.</summary>
    internal static void AddTrial(string family, double optical, IEnumerable<int> weights)
    {
        var font = new FontInstancer(File.ReadAllBytes(Path));
        FontManager.Current.AddFontCollection(new Collection([.. weights.Select(w => (family, w, font.Create(family, w, w, optical, 0)))], "fonts:Trial" + family));
    }

    private sealed class Collection(List<(string Family, int Weight, byte[] Data)> made, string address = Collection.Address) : FontCollectionBase
    {
        public const string Address = "fonts:PsvhSystem";

        private readonly Dictionary<string, SortedList<int, IGlyphTypeface>> _faces = [];

        public override Uri Key { get; } = new(address);

        public bool IsComplete { get; private set; }

        public override int Count => _faces.Count;

        public override FontFamily this[int index] => new(address + "#" + _faces.Keys.ElementAt(index));

        /// <summary>Avalonia giấu hàm tạo phông từ luồng dữ liệu khỏi trình biên dịch nên gọi qua reflection; bản sau có đổi thì coi như không có phông hệ thống.</summary>
        private static IGlyphTypeface? Load(IFontManagerImpl fontManager, byte[] data)
        {
            var create = typeof(IFontManagerImpl).GetMethod("TryCreateGlyphTypeface", [typeof(Stream), typeof(FontSimulations), typeof(IGlyphTypeface).MakeByRefType()]);
            object?[] arguments = [new MemoryStream(data), FontSimulations.None, null];
            return create?.Invoke(fontManager, arguments) is true ? arguments[2] as IGlyphTypeface : null;
        }

        public override void Initialize(IFontManagerImpl fontManager)
        {
            var good = 0;
            foreach (var (family, weight, data) in made)
            {
                if (Load(fontManager, data) is { } face && face.TryGetGlyph('Đ', out _) && face.TryGetGlyph('Ж', out _))
                {
                    if (!_faces.TryGetValue(family, out var weights))
                    {
                        _faces[family] = weights = [];
                    }

                    weights[weight] = face;
                    good++;
                }
            }

            IsComplete = good == made.Count;
        }

        public override bool TryGetGlyphTypeface(string familyName, FontStyle style, FontWeight weight, FontStretch stretch, [NotNullWhen(true)] out IGlyphTypeface? glyphTypeface)
        {
            glyphTypeface = _faces.TryGetValue(familyName, out var weights) ? weights.MinBy(w => Math.Abs(w.Key - (int)weight)).Value : null;
            return glyphTypeface != null;
        }

        public override IEnumerator<FontFamily> GetEnumerator() => Enumerable.Range(0, Count).Select(i => this[i]).GetEnumerator();
    }
}
