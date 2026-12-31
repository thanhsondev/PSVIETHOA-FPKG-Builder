using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using PsViethoa.FpkgBuilder.App.Services;
using PsViethoa.FpkgBuilder.App.ViewModels.Shell;
using PsViethoa.FpkgBuilder.Core.Localization;
using PsViethoa.FpkgBuilder.Core.Models;
using PsViethoa.FpkgBuilder.Core.Services;

namespace PsViethoa.FpkgBuilder.App.ViewModels;

/// <summary>
/// Các DLC của nguồn đang chọn, theo dlc_emu.ini của nó: chúng nằm ở đâu khi tạo gói game (<see cref="DlcPlace"/>), và tấm "Chọn DLC" để tạo riêng một, vài hay tất cả gói DLC
/// (<see cref="DlcJob"/>).
/// </summary>
public sealed partial class MainViewModel
{
    private DlcChoice? _dlc;
    private DlcJob? _dlcJob;
    private bool _isChoosingDlc;
    private DlcShelf? _dlcShelf;
    private IReadOnlyList<string> _emulatorOnly = [];
    private string _dlcSource = string.Empty;

    /// <summary>Danh sách DLC của game đang chọn.</summary>
    public DlcChoice Dlc => _dlc ??= new DlcChoice(_settings, item => DlcShelf.Find(item, DlcBuildOptions.For(NewRequest())) != null, items => _ = DlcJob.StartAsync(items)) { Changed = ShowDlcChoice, Renamed = RefreshReadyDlc };

    /// <summary>Lượt tạo riêng gói DLC.</summary>
    public DlcJob DlcJob => _dlcJob ??= new DlcJob(this, _settings, _dialogs);

    /// <summary>Các bước của lượt đó đang thế chỗ cho trang Tạo PKG.</summary>
    public bool ShowsDlcJob => DlcJob.Job.IsShown && !IsUpdateMode;

    /// <summary>Đã quay lại tuỳ chọn mà chưa có gói game nào mới hơn: nút cài và nút mở thư mục của các gói DLC vừa tạo ở lại trên thẻ.</summary>
    public bool ShowsDlcPackages => DlcJob.HasPackages && !IsBuilding && !HasNewPackages && !IsUpdateMode;

    /// <summary>Lượt chạy gần nhất ở trang Tạo PKG là lượt tạo riêng DLC: hàng "Nhật ký" mở lại nó, không mở lượt gói game cũ hơn.</summary>
    internal bool IsLastJobDlc { get; set; }

    [RelayCommand]
    private void OpenLogs() => (IsLastJobDlc && !IsUpdateMode ? DlcJob.Job : BuildJob).OpenHistoryCommand.Execute(null);

    internal void RaiseDlcJob()
    {
        OnPropertyChanged(nameof(ShowsDlcJob));
        OnPropertyChanged(nameof(ShowsDlcPackages));
        BuildCommand.NotifyCanExecuteChanged();
    }

    internal DlcShelf DlcShelf
    {
        get
        {
            if (_dlcShelf == null)
            {
                _dlcShelf = new DlcShelf();
                _dlcShelf.Changed += RefreshReadyDlc;
            }

            return _dlcShelf;
        }
    }

    /// <summary>Đổi chỗ lưu, mức nén, tên hay Content ID thì gói DLC có sẵn không còn đúng: danh sách và nút chính phải nói ngay điều đó.</summary>
    private void RefreshReadyDlc()
    {
        if (Dlc.Items.Count > 0)
        {
            Dlc.RefreshReady();
            OnPropertyChanged(nameof(BuildButtonText));
        }
    }

    /// <summary>Giá trị của <see cref="DlcPlace"/>, theo thứ tự trên thanh chọn.</summary>
    private const int DlcInside = 0, DlcOwn = 1, DlcNone = 2;

    /// <summary>Lượt tạo PKG này làm cả gói DLC.</summary>
    private bool MakesDlc => DlcPlace == DlcOwn && ShowDlcSwitch && Dlc.HasChosen;

    /// <summary>Những DLC đi cùng game mà chưa có gói đúng như đang chọn.</summary>
    private IEnumerable<DlcItem> MissingDlc(DlcBuildOptions options) => Dlc.Chosen.Where(item => DlcShelf.Find(item, options) == null);

    /// <summary>Nguồn có danh sách DLC.</summary>
    [ObservableProperty] private bool _hasDlcList;

    /// <summary>Bản update tự theo gói gốc, dự án .gp5 tự khai báo từng tệp: ở hai chỗ đó không có gì để chọn.</summary>
    public bool ShowDlcSwitch => !IsUpdateMode && !IsGp5Source;

    public bool ShowDlcGroup => HasDlcEmuWarning && ShowDlcSwitch;

    /// <summary>Những quyền trong danh sách mà không gói DLC nào thay được.</summary>
    public string DlcWarning => _emulatorOnly.Count > 0 ? Loc.F("Dlc.EmulatorOnly", string.Join(", ", _emulatorOnly)) : string.Empty;

    public bool ShowDlcWarning => _emulatorOnly.Count > 0 && DlcPlace != DlcInside && ShowDlcSwitch;

    /// <summary>
    /// DLC ở đâu khi tạo gói game. 0 = trong gói game: giữ bộ giả lập như các bản trước (mặc định, chủ dự án chọn). 1 = gói riêng: gói game bỏ bộ giả lập và dữ liệu DLC, mỗi DLC đã chọn thành một
    /// gói trong cùng lượt, PS5 coi chúng là nội dung thêm. 2 = bỏ: chỉ có game.
    /// </summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(DlcPlaceNote), nameof(CanKeepDlcEmu), nameof(ShowDlcWarning), nameof(BuildButtonText), nameof(DlcSheetNote), nameof(IsBuildDone), nameof(ResultCaption), nameof(ResultAmount), nameof(ResultNote))]
    private int _dlcPlace;

    /// <summary>Gói đang hiện ở thẻ kết quả được tạo với lựa chọn nào: gạt sang chỗ khác thì thẻ nói về lượt sắp tới.</summary>
    private int _madePlace;

    partial void OnDlcPlaceChanged(int value) => RefreshDiskInfo();

    public string DlcPlaceNote => Loc.T(DlcPlace switch { DlcOwn => "Dlc.Where.Own.Note", DlcNone => "Dlc.Where.None.Note", _ => "Dlc.Where.Inside.Note" });

    /// <summary>Câu mở đầu tấm chọn; chỉ khi DLC là gói riêng thì lựa chọn ở đó mới đi cùng gói game.</summary>
    public string DlcSheetNote => Loc.T("Dlc.SheetNote") + (DlcPlace == DlcOwn ? " " + Loc.T("Dlc.SheetNote.WithGame") : string.Empty);

    /// <summary>Lựa chọn chỉ có nghĩa khi bộ giả lập còn trong gói. Bản update tự theo gói gốc nên ở đó nó luôn có nghĩa.</summary>
    public bool CanKeepDlcEmu => !ShowDlcSwitch || DlcPlace == DlcInside;

    /// <summary>Trang gắn vào: mở tấm chọn DLC, xong khi tấm đóng lại.</summary>
    public Func<Task>? ShowDlcSheet { get; set; }

    [RelayCommand]
    private async Task ChooseDlcAsync()
    {
        Dlc.Refresh(Title);
        if (ShowDlcSheet is { } show)
        {
            _isChoosingDlc = true;
            DlcJob.RefreshExpected();
            await show();
            _isChoosingDlc = false;
            SettingsService.Save(_settings);
        }
    }

    /// <summary>Bấm tạo khi chưa có thư mục lưu: chỉ đúng ô phải điền.</summary>
    internal void AskForOutput()
    {
        _attemptedBuild = true;
        RefreshValidation();
        ErrorBanner = Loc.T("Val.OutputRequired");
        FocusFieldRequested?.Invoke(this, BuildPreparer.FieldOutput);
    }

    /// <summary>Danh sách DLC hay lựa chọn vừa đổi.</summary>
    private void ShowDlcChoice()
    {
        HasDlcList = Dlc.Items.Count > 0;
        OnPropertyChanged(nameof(DlcWarning));
        OnPropertyChanged(nameof(ShowDlcWarning));
        OnPropertyChanged(nameof(BuildButtonText));
        RefreshDiskInfo();
        if (_isChoosingDlc)
        {
            DlcJob.RefreshExpected();
        }
    }

    /// <summary>Dữ liệu của DLC không chọn không vào gói nào, nên không tính vào cỡ dự kiến. Mọi thứ ở trong gói game thì không bỏ gì.</summary>
    private List<string> DlcLeftOut()
    {
        if (DlcPlace == DlcInside || IsUpdateMode || (DlcPlace == DlcOwn && !Dlc.IsPartial))
        {
            return [];
        }

        var used = (DlcPlace == DlcNone ? [] : Dlc.Chosen).Select(item => item.Folder).OfType<string>().ToHashSet(StringComparer.OrdinalIgnoreCase);
        return Dlc.Items.Where(item => item is { IsSeparable: true, Folder: not null } && !used.Contains(item.Folder)).Select(item => item.Folder!).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
    }

    /// <summary>Các gói DLC đi cùng gói game vừa tạo.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ResultCaption), nameof(ResultAmount), nameof(ResultNote))]
    private IReadOnlyList<string> _dlcPackages = [];

    /// <summary>Đọc được dlc_emu.ini của nguồn, hoặc nguồn không có nó.</summary>
    private void ApplyDlcEmuInfo(DlcEmuInfo info)
    {
        HasDlcEmuWarning = info.Present;
        _emulatorOnly = [];
        var source = SourcePath.Trim();
        Dlc.Show([], null, _dlcSource != source);
        _dlcSource = source;
        ShowDlcChoice();
        if (!info.Present)
        {
            return;
        }

        Log(LogLevel.Info, Loc.F("Cli.DlcEmu", DlcEmuInspector.Describe(info)));
        _ = Task.Run(() => DlcPlan.Read(source, CancellationToken.None)).ContinueWith(task =>
        {
            if (task.IsCompletedSuccessfully && string.Equals(SourcePath.Trim(), source, StringComparison.Ordinal))
            {
                _emulatorOnly = task.Result.EmulatorOnly;
                Dlc.Show(task.Result.Items, Title, false);
                ShowDlcChoice();
            }
        }, TaskScheduler.FromCurrentSynchronizationContext());
    }

    /// <summary>Các gói DLC của lượt vừa xong lên thẻ kết quả, kể cả những gói có sẵn từ trước. False khi có gói hỏng: lượt này kết thúc bằng lỗi, những gói tạo được vẫn cài được.</summary>
    private bool ShowDlc(IReadOnlyList<DlcBuildResult> results)
    {
        var options = DlcBuildOptions.For(NewRequest());
        foreach (var result in results.Where(result => result.Success))
        {
            if (Dlc.Items.FirstOrDefault(item => item.Entry.ContentId == result.Entry.ContentId) is { } item)
            {
                DlcShelf.Put(item, options, result.OutputPath!);
            }
        }

        var ready = _jobIsUpdate || DlcPlace != DlcOwn ? [] : Dlc.Chosen.Select(item => DlcShelf.Find(item, options)).OfType<string>();
        DlcPackages = ready.Concat(results.Where(result => result.Success).Select(result => result.OutputPath!)).Distinct(StringComparer.Ordinal).ToList();
        _resultBytes += DlcPackages.Sum(path => new FileInfo(path).Length);
        var failed = results.Where(result => !result.Success && !result.IsSkipped).ToList();
        if (failed.Count == 0)
        {
            return true;
        }

        SetStatus(StatusKind.Error, "Dlc.DoneSome", results.Count(result => result.Success), results.Count(result => result.Success) + failed.Count);
        ErrorBanner = DlcJob.Explain(failed);
        return false;
    }
}
