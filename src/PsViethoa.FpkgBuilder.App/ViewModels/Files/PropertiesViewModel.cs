using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using PsViethoa.FpkgBuilder.App.Services;
using PsViethoa.FpkgBuilder.Core.Localization;
using PsViethoa.FpkgBuilder.Core.Ps5;
using PsViethoa.FpkgBuilder.Core.Services;

namespace PsViethoa.FpkgBuilder.App.ViewModels.Files;

/// <summary>Chín ô quyền kiểu Unix và số bát phân của chúng.</summary>
public sealed partial class ModeEditor(int mode) : ObservableObject
{
    public int Mode { get; private set; } = mode & 0xFFF;

    public string Octal => Convert.ToString(Mode, 8).PadLeft(3, '0');

    private bool this[int bit]
    {
        get => (Mode & bit) != 0;
        set
        {
            Mode = value ? Mode | bit : Mode & ~bit;
            OnPropertyChanged(string.Empty);
        }
    }

    public bool OwnerRead { get => this[256]; set => this[256] = value; }

    public bool OwnerWrite { get => this[128]; set => this[128] = value; }

    public bool OwnerRun { get => this[64]; set => this[64] = value; }

    public bool GroupRead { get => this[32]; set => this[32] = value; }

    public bool GroupWrite { get => this[16]; set => this[16] = value; }

    public bool GroupRun { get => this[8]; set => this[8] = value; }

    public bool OtherRead { get => this[4]; set => this[4] = value; }

    public bool OtherWrite { get => this[2]; set => this[2] = value; }

    public bool OtherRun { get => this[1]; set => this[1] = value; }
}

/// <summary>Quyền muốn đặt và có áp cho mọi thứ bên trong không.</summary>
public sealed record ModeChoice(int Mode, bool Recursive);

/// <summary>Cửa sổ Thuộc tính: dung lượng (thư mục thì đo khi được yêu cầu), quyền, mã kiểm tra và so với mã có sẵn.</summary>
public sealed partial class PropertiesViewModel(FileItem item, Func<Task<ConsoleFiles>> connect, ConsoleHub hub, Func<Task<string?>>? pickFile = null) : ObservableObject
{
    private readonly CancellationTokenSource _closed = new();

    public FileItem Item { get; } = item;

    public string Name => Item.Name;

    public string Path => Item.Path;

    public string TypeText => Item.IsFolder ? Loc.T("Files.Folder") : Item.TypeText.Length > 0 ? Item.TypeText : Loc.T("Files.File");

    public string DateText => Item.Modified is { } date ? Words.DateAndTime(date, seconds: true) : "–";

    public string? LinkText => Item.Remote?.LinkTarget;

    public bool HasLink => LinkText is { Length: > 0 };

    public bool IsConsole => Item.Remote != null;

    // ───────── Dung lượng ─────────

    [ObservableProperty] private string _sizeText = item.IsFolder ? "–" : Exact(item.Size);

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanMeasure))]
    private bool _isMeasuring;

    private bool _measured;

    public bool CanMeasure => Item.IsFolder && IsConsole && !IsMeasuring && !_measured;

    private static string Exact(long bytes) => bytes < 1024 ? bytes + " B" : Formatters.Size(bytes) + " (" + bytes.ToString("N0", System.Globalization.CultureInfo.InvariantCulture) + " B)";

    [RelayCommand]
    private async Task MeasureAsync()
    {
        IsMeasuring = true;
        SizeText = Loc.T("Files.Measuring");
        try
        {
            var files = await connect();
            var usage = await Task.Run(() => files.Link.Client.MeasureAsync(Path, _closed.Token));
            SizeText = Words.Join(Formatters.Size(usage.Bytes) + (usage.Partial ? "+" : string.Empty), Loc.F("Files.Inside", usage.Files, usage.Folders));
            _measured = true;
        }
        catch (Exception ex)
        {
            SizeText = hub.Describe(ex);
        }
        finally
        {
            IsMeasuring = false;
        }
    }

    // ───────── Quyền ─────────

    public ModeEditor Mode { get; } = new(item.Remote?.Mode ?? 0);

    [ObservableProperty] private bool _recursive;

    public bool IsFolder => Item.IsFolder;

    /// <summary>Quyền đã đổi khi đóng bằng Áp dụng.</summary>
    public ModeChoice? Changed => IsConsole && (Mode.Mode != (Item.Remote!.Mode & 0xFFF) || Recursive) ? new ModeChoice(Mode.Mode, Recursive) : null;

    // ───────── Mã kiểm tra ─────────

    public bool CanHash => !Item.IsFolder;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasHashes), nameof(NeedsHash), nameof(CrcText), nameof(ShaText), nameof(CompareText), nameof(IsMatch), nameof(IsMismatch))]
    private FileHashes? _hashes;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(NeedsHash))]
    private bool _isHashing;

    [ObservableProperty] private double _hashPercent;

    [ObservableProperty] private string _hashError = string.Empty;

    public string CrcText => Hashes?.Crc32 ?? string.Empty;

    public string ShaText => Hashes?.Sha256 ?? string.Empty;

    /// <summary>So với một tệp trên máy tính: tính mã của cả hai rồi nói có giống nhau không.</summary>
    [RelayCommand]
    private async Task CompareFileAsync()
    {
        if (pickFile == null || await pickFile() is not { } path)
        {
            return;
        }

        try
        {
            var local = await Task.Run(() => HashLocal(path, new Progress<double>(), _closed.Token));
            if (Hashes == null)
            {
                await HashAsync();
            }

            Expected = local.Sha256;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            HashError = hub.Describe(ex);
        }
    }

    public bool HasHashes => Hashes != null;

    public bool NeedsHash => CanHash && Hashes == null && !IsHashing;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CompareText), nameof(IsMatch), nameof(IsMismatch))]
    private string _expected = string.Empty;

    private string ExpectedHex => new(Expected.Where(char.IsAsciiHexDigit).ToArray());

    public bool IsMatch => Hashes is { } h && ExpectedHex.Length > 0 && (ExpectedHex.Equals(h.Sha256, StringComparison.OrdinalIgnoreCase) || ExpectedHex.Equals(h.Crc32, StringComparison.OrdinalIgnoreCase));

    public bool IsMismatch => HasHashes && ExpectedHex.Length is 8 or 64 && !IsMatch;

    public string CompareText => IsMatch ? Loc.T("Files.Hash.Match") : IsMismatch ? Loc.T("Files.Hash.Mismatch") : string.Empty;

    [RelayCommand]
    private async Task HashAsync()
    {
        IsHashing = true;
        HashError = string.Empty;
        HashPercent = 0;
        var progress = new Progress<double>(value => HashPercent = value);
        try
        {
            if (IsConsole)
            {
                var files = await connect();
                Hashes = await Task.Run(() => files.HashAsync(Path, progress, _closed.Token));
            }
            else
            {
                Hashes = await Task.Run(() => HashLocal(Path, progress, _closed.Token));
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            HashError = hub.Describe(ex);
        }
        finally
        {
            IsHashing = false;
        }
    }

    private static FileHashes HashLocal(string path, IProgress<double> progress, CancellationToken ct)
    {
        using var stream = File.OpenRead(path);
        using var sha = System.Security.Cryptography.IncrementalHash.CreateHash(System.Security.Cryptography.HashAlgorithmName.SHA256);
        var crc = uint.MaxValue;
        var buffer = new byte[1 << 20];
        long done = 0;
        for (int read; (read = stream.Read(buffer)) > 0;)
        {
            ct.ThrowIfCancellationRequested();
            sha.AppendData(buffer, 0, read);
            foreach (var b in buffer.AsSpan(0, read))
            {
                crc = CrcTable[(crc ^ b) & 0xFF] ^ (crc >> 8);
            }

            done += read;
            progress.Report(stream.Length > 0 ? done * 100.0 / stream.Length : 100);
        }

        return new FileHashes((~crc).ToString("x8"), Convert.ToHexString(sha.GetHashAndReset()).ToLowerInvariant());
    }

    private static readonly uint[] CrcTable = Enumerable.Range(0, 256).Select(i =>
    {
        var value = (uint)i;
        for (var bit = 0; bit < 8; bit++)
        {
            value = (value & 1) != 0 ? 0xEDB88320 ^ (value >> 1) : value >> 1;
        }

        return value;
    }).ToArray();

    /// <summary>Đóng cửa sổ thì dừng đo và tính mã.</summary>
    public void Close() => _closed.Cancel();
}
