using System.ComponentModel;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Threading;
using Avalonia.VisualTree;
using PsViethoa.FpkgBuilder.App.Controls;
using PsViethoa.FpkgBuilder.App.ViewModels;

namespace PsViethoa.FpkgBuilder.App.Views;

/// <summary>Trang Game: mọi game đã cài như một kệ đĩa. Bấm một hộp (hoặc Enter) thì mở tấm chi tiết của game đó; nháy đúp thì mở game.</summary>
public sealed partial class GamesView : UserControl
{
    public GamesView()
    {
        InitializeComponent();
        // Bìa chỉ được giữ trong lúc ô của nó có mặt trên kệ.
        Shelf.ContainerPrepared += (_, e) =>
        {
            if (e.Index < Shelf.ItemsView.Count && Shelf.ItemsView[e.Index] is GameRow row)
            {
                _held[e.Container] = row;
                row.Hold();
            }
        };
        Shelf.ContainerClearing += (_, e) =>
        {
            if (_held.Remove(e.Container, out var row))
            {
                row.Release();
            }
        };
        Shelf.Tapped += (_, e) =>
        {
            if ((e.Source as Visual)?.FindAncestorOfType<ListBoxItem>(includeSelf: true) != null)
            {
                ShowDetail();
            }
        };
        Shelf.KeyDown += (_, e) =>
        {
            if (e.Key == Key.Enter)
            {
                e.Handled = true;
                ShowDetail();
            }
        };
        DataContextChanged += (_, _) =>
        {
            if (_watched != null)
            {
                _watched.PropertyChanged -= OnGamesChanged;
            }

            _watched = Games;
            if (_watched != null)
            {
                _watched.ShowDetail = ShowDetail;
                _watched.Dump.ShowSheet = ShowDump;
                _watched.PropertyChanged += OnGamesChanged;
            }
        };
    }

    private readonly Dictionary<Control, GameRow> _held = [];

    private GamesViewModel? _watched;

    private GamesViewModel? Games => DataContext as GamesViewModel;

    /// <summary>Xếp lại hay tìm thì xem từ đầu kệ, không nhảy tới chỗ game đang được chọn sẵn vừa rơi vào.</summary>
    private void OnGamesChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(GamesViewModel.SortIndex) or nameof(GamesViewModel.Filter))
        {
            Page.ToTop();
        }
    }

    private void ShowDump()
    {
        if (Games is { } games)
        {
            _ = SheetBody.ShowAsync(this, new DumpSheet { DataContext = games.Dump });
        }
    }

    private async void ShowDetail()
    {
        if (Games is not { Selected: { } shown } games)
        {
            return;
        }

        // Thông báo hiện cả trong tấm: chuyện của game trước không được theo sang game này. Xoá ở đây chứ không phải lúc vừa nhấn chuột, vì dải thông báo biến mất
        // giữa hai nhịp nhấn và thả thì cả kệ dịch lên và cú bấm trượt.
        games.CloseNoticeCommand.Execute(null);
        var sheet = new GameSheet { DataContext = games };
        var open = true;

        // Game của tấm này vừa bị gỡ: đóng tấm, không để nó hiện sang game khác với nút Gỡ của game khác. Đợi một nhịp vì đọc lại kệ thì mục chọn trống trong chốc lát.
        void Follow(object? sender, PropertyChangedEventArgs e)
        {
            if (e.PropertyName == nameof(GamesViewModel.Selected))
            {
                Dispatcher.UIThread.Post(() =>
                {
                    if (open && games.Selected?.TitleId != shown.TitleId)
                    {
                        sheet.Close();
                    }
                });
            }
        }

        games.PropertyChanged += Follow;
        await SheetBody.ShowAsync(this, sheet);
        open = false;
        games.PropertyChanged -= Follow;
    }
}
