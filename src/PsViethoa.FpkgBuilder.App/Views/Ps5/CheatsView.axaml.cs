using Avalonia.Controls;
using PsViethoa.FpkgBuilder.App.ViewModels;

namespace PsViethoa.FpkgBuilder.App.Views;

/// <summary>Trang Cheat: thả tệp cheat vào đâu cũng được.</summary>
public sealed partial class CheatsView : UserControl
{
    public CheatsView()
    {
        InitializeComponent();
        DropFiles.Attach(this, CheatsViewModel.Accepts, paths => _ = (DataContext as CheatsViewModel)?.ImportFilesAsync(paths));
        // Tên nhóm nằm chung danh sách để danh sách dài vẫn chỉ dựng những hàng đang thấy, nhưng không chọn được.
        LibraryList.ContainerPrepared += (_, e) => e.Container.IsEnabled = LibraryList.Items[e.Index] is LibraryGameRow;
    }
}
