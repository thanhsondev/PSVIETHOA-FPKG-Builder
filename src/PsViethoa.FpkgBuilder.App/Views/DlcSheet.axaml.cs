using Avalonia.Controls;
using Avalonia.Threading;
using PsViethoa.FpkgBuilder.App.Controls;

namespace PsViethoa.FpkgBuilder.App.Views;

/// <summary>Tấm chọn DLC: đánh dấu những gói muốn lấy rồi tạo ngay, hoặc tạo riêng từng dòng.</summary>
public sealed partial class DlcSheet : SheetBody
{
    public DlcSheet()
    {
        InitializeComponent();
        // Lệnh của nút chạy ngay sau sự kiện này: đợi nó chạy rồi tấm mới nhường chỗ, đóng sớm hơn thì nút mất lệnh.
        AddHandler(Button.ClickEvent, (_, e) =>
        {
            if (e.Source is Button { Command: not null })
            {
                Dispatcher.UIThread.Post(Close);
            }
        });
    }
}
