namespace PsViethoa.FpkgBuilder.Core.Models;

/// <summary>Kết quả sau khi tạo và kiểm tra gói.</summary>
public sealed record BuildOutcome(
    string OutputPath,
    IReadOnlyList<string> Warnings,
    PackageVerification Verification,
    TimeSpan Elapsed)
{
    /// <summary>Các gói DLC tạo cùng lượt (<see cref="BuildRequest.DlcAsPackages"/>), kể cả gói hỏng; gói game vẫn xong khi một gói DLC hỏng.</summary>
    public IReadOnlyList<Services.DlcBuildResult> Dlc { get; init; } = [];

    /// <summary>Bản update tạo từ một thư mục update: số tệp dữ liệu trong thư mục đó mà nó thật sự đổi. Null khi không so.</summary>
    public int? UpdatedFiles { get; init; }

    /// <summary>Mọi gói của lượt, theo thứ tự phải cài: game trước, rồi DLC.</summary>
    public IReadOnlyList<string> Packages => [OutputPath, .. Dlc.Select(item => item.OutputPath).OfType<string>()];
}

/// <summary>Kết quả kiểm tra cấu trúc tệp PKG.</summary>
public sealed record PackageVerification(
    string ContainerType,
    long Length,
    byte SignedByte,
    ushort OuterMode,
    string? SeedMarker,
    string? Sha256,
    string? ContentId,
    int EntryCount,
    bool IsOfficial,
    ContentVerification? Contents = null)
{
    public string ContainerLabel => ContainerType switch
    {
        "FullDebug" => Localization.Loc.T("Container.FullDebug"),
        "FullRetail" => Localization.Loc.T("Container.FullRetail"),
        "Meta" => Localization.Loc.T("Container.Meta"),
        "Update" => Localization.Loc.T("Container.Update"),
        _ => ContainerType,
    };
}

/// <summary>
/// Kết quả kiểm tra nội dung gói bằng engine (VerifyPackageQuick / VerifyPackageFull của fpkg-gui 0.6.8): dải phân đoạn, chữ ký
/// CNT, toàn bộ bố cục PlayGo, superblock PFS ngoài, bố cục NAPS, inode PFS trong, thư mục SI; bản đầy đủ còn đối chiếu mọi khối PFS
/// ngoài với imagedigs.dat và giải nén thử mọi tệp trong bộ nhớ. Không ghi gì ra đĩa.
/// </summary>
public sealed record ContentVerification(
    bool IsFull,
    TimeSpan Elapsed,
    IReadOnlyList<string> Checks,
    IReadOnlyList<ContentVerificationIssue> Issues,
    int FileCount,
    int FilesDecoded,
    int OuterBlockCount,
    int OuterBlocksVerified,
    long UnpackedBytes)
{
    public bool IsValid => Issues.Count == 0;
}

/// <summary>Một hạng mục kiểm tra không đạt (Stage: tên hạng mục của engine).</summary>
public sealed record ContentVerificationIssue(string Stage, string Message)
{
    public override string ToString() => Stage + ": " + Message;
}

/// <summary>Ảnh chụp tiến trình tại một thời điểm.</summary>
/// <param name="DoneBytes">Dữ liệu nguồn đã đóng vào gói, trên <paramref name="TotalBytes"/>; tổng bằng 0 = chưa biết.</param>
/// <param name="WrittenBytes">Gói đã ghi được bao nhiêu; âm = đang đọc để đối chiếu, chưa ghi gì.</param>
/// <param name="DlcNumber">Đang tạo gói DLC thứ mấy trên <paramref name="DlcCount"/>; 0 = đang làm gói game.</param>
public sealed record BuildProgress(
    string Phase,
    double PhasePercent,
    double OverallPercent,
    TimeSpan Elapsed,
    TimeSpan? Eta,
    int PhaseNumber,
    bool IsComplete,
    string? Throughput = null,
    long DoneBytes = 0,
    long TotalBytes = 0,
    long WrittenBytes = 0,
    int DlcNumber = 0,
    int DlcCount = 0);

/// <summary>Thống kê thư mục nguồn.</summary>
public sealed record FolderStats(
    long FileCount,
    long DirectoryCount,
    long TotalBytes,
    long LargestFileBytes,
    TimeSpan ScanDuration);

/// <summary>Đánh giá dung lượng trống cho một lần tạo gói.</summary>
public sealed record DiskSpaceReport(
    string OutputVolume,
    long OutputFreeBytes,
    string TemporaryVolume,
    long TemporaryFreeBytes,
    long EstimatedTemporaryBytes,
    long EstimatedOutputBytes,
    bool SameVolume,
    bool Sufficient,
    string Summary);

/// <summary>Một lỗi nhập liệu gắn với một trường cụ thể.</summary>
public sealed record ValidationError(string Field, string Message);

/// <summary>Cấu hình tốc độ/nén đóng gói sẵn (tên/mô tả lấy từ bảng chuỗi theo Id).</summary>
public sealed record BuildPreset(
    string Id,
    KrakenBackendKind Backend,
    int KrakenLevel,
    PfsFormat PfsFormat = PfsFormat.V2,
    bool ShuffleAnalysis = false)
{
    public string Name => Localization.Loc.T($"Preset.{Id}.Name");

    public string Short => Localization.Loc.T($"Preset.{Id}.Short");

    public string Tagline => Localization.Loc.T($"Preset.{Id}.Tagline");

    public string Detail => Localization.Loc.T($"Preset.{Id}.Detail");
}

/// <summary>Tệp rác hệ điều hành tìm thấy trong thư mục nguồn.</summary>
public sealed record JunkFile(string Path, long Length, bool IsDirectory, bool IsReadOnly = false);
