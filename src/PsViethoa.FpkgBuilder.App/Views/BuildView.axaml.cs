using Avalonia;
using Avalonia.Controls;
using Avalonia.Threading;
using Avalonia.VisualTree;
using PsViethoa.FpkgBuilder.App.Controls;
using PsViethoa.FpkgBuilder.App.Services;
using PsViethoa.FpkgBuilder.App.ViewModels;
using PsViethoa.FpkgBuilder.Core.ExFat;
using PsViethoa.FpkgBuilder.Core.Services;

namespace PsViethoa.FpkgBuilder.App.Views;

/// <summary>
/// Trang Tạo PS5 PKG và Tạo bản update (cùng một màn hình, DataContext là MainViewModel): đưa con trỏ về ô bị lỗi,
/// nhận thư mục game / ảnh đĩa thả vào.
/// </summary>
public sealed partial class BuildView : UserControl
{
    private MainViewModel? _attached;

    public BuildView()
    {
        InitializeComponent();
        DropFiles.Attach(this, paths => ViewModel is { IsBuilding: false } && SourceOf(paths) != null, OnDropped);
        DataContextChanged += (_, _) => Attach();
    }

    private void OnDropped(IReadOnlyList<string> paths, Visual? over)
    {
        if (ViewModel is not { } vm)
        {
            return;
        }

        // Trang Bản update nhận .pkg làm gói gốc hoặc bản update đang có; ở trang Tạo PKG thì gói thả nhầm để thẻ nguồn nói.
        var packages = vm.IsUpdateMode ? paths.Where(path => Path.GetExtension(path).ToLowerInvariant() is ".pkg" or ".fpkg" && File.Exists(path)).ToList() : [];
        var rest = paths.Except(packages).ToList();
        _ = vm.AcceptDropAsync(packages, rest.Count > 0 ? SourceOf(rest) : null, over?.FindAncestorOfType<Group>(includeSelf: true) == InstalledGroup);
    }

    private MainViewModel? ViewModel => DataContext as MainViewModel;

    private void Attach()
    {
        if (_attached != null)
        {
            _attached.FocusFieldRequested -= OnFocusFieldRequested;
        }

        _attached = ViewModel;
        if (_attached != null)
        {
            _attached.FocusFieldRequested += OnFocusFieldRequested;
            _attached.ShowDlcSheet = () => SheetBody.ShowAsync(this, new DlcSheet { DataContext = _attached });
        }
    }

    private void OnFocusFieldRequested(object? sender, string field)
    {
        Control? target = field switch
        {
            BuildPreparer.FieldSource => SourceBox,
            BuildPreparer.FieldOutput => OutputBox,
            BuildPreparer.FieldContentId => ContentIdBox,
            BuildPreparer.FieldVersion => VersionBox,
            BuildPreparer.FieldTemporary => TempBox,
            BuildPreparer.FieldPasscode => PasscodeBox,
            BuildPreparer.FieldThreads => CpuCoresBox,
            BuildPreparer.FieldPlayGo => PlayGoBox,
            BuildPreparer.FieldSdk => SdkCombo,
            BuildPreparer.FieldPublishingTools => DllBox,
            BuildPreparer.FieldKrakenLevel => BackendCombo,
            BuildPreparer.FieldExFat => ExFatCombo,
            _ => null,
        };

        if (target == null)
        {
            return;
        }

        var advancedFields = new[]
        {
            BuildPreparer.FieldTemporary, BuildPreparer.FieldPasscode, BuildPreparer.FieldPlayGo,
            BuildPreparer.FieldSdk, BuildPreparer.FieldPublishingTools, BuildPreparer.FieldKrakenLevel, BuildPreparer.FieldExFat,
        };
        if (ViewModel != null && advancedFields.Contains(field))
        {
            ViewModel.AdvancedExpanded = true;
        }

        Dispatcher.UIThread.Post(() =>
        {
            target.BringIntoView();
            target.Focus();
            if (target is TextBox textBox)
            {
                textBox.SelectAll();
            }
        }, DispatcherPriority.Background);
    }

    /// <summary>Nguồn trong những gì được thả: thư mục ứng dụng, ảnh đĩa, dự án .gp5, hoặc thư mục game chứa tệp đó. Không có gì hợp thì lấy tệp đầu tiên, thẻ nguồn sẽ nói nó là gì.</summary>
    private static string? SourceOf(IReadOnlyList<string> paths)
    {
        foreach (var path in paths)
        {
            if (Directory.Exists(path))
            {
                return path;
            }

            if (File.Exists(path) && (SourceLocator.HasGp5Extension(path) || SourceLocator.HasImageExtension(path) || ExFatImage.IsExFatFile(path) || UfsImage.IsUfsFile(path) || PfsContainer.IsContainer(path)))
            {
                return path;
            }

            var parent = Path.GetDirectoryName(path);
            if (parent != null && Directory.Exists(Path.Combine(parent, "sce_sys")))
            {
                return parent;
            }
        }

        return paths.FirstOrDefault(File.Exists);
    }
}
