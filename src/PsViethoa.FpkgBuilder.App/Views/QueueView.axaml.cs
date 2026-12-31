using Avalonia.Controls;
using PsViethoa.FpkgBuilder.App.ViewModels;
using PsViethoa.FpkgBuilder.Core.ExFat;
using PsViethoa.FpkgBuilder.Core.Services;

namespace PsViethoa.FpkgBuilder.App.Views;

/// <summary>Trang Hàng chờ: thả nhiều thư mục game / ảnh đĩa (hoặc cả ổ dump) để xếp hàng.</summary>
public partial class QueueView : UserControl
{
    public QueueView()
    {
        InitializeComponent();
        DropFiles.Attach(this, paths => SourcesOf(paths).Count > 0, paths => _ = ViewModel?.AddPathsAsync(SourcesOf(paths)));
    }

    private QueueViewModel? ViewModel => DataContext as QueueViewModel;

    /// <summary>Mọi đường dẫn thả vào: thư mục, tệp ảnh/dự án, hoặc thư mục cha của tệp nằm trong thư mục game.</summary>
    private static List<string> SourcesOf(IReadOnlyList<string> paths)
    {
        var result = new List<string>();
        foreach (var path in paths)
        {
            if (Directory.Exists(path))
            {
                result.Add(path);
                continue;
            }

            if (File.Exists(path) && (SourceLocator.HasGp5Extension(path) || SourceLocator.HasImageExtension(path) || ExFatImage.IsExFatFile(path) || UfsImage.IsUfsFile(path)))
            {
                result.Add(path);
                continue;
            }

            var parent = Path.GetDirectoryName(path);
            if (parent != null && Directory.Exists(Path.Combine(parent, "sce_sys")))
            {
                result.Add(parent);
            }
        }

        return result;
    }
}
