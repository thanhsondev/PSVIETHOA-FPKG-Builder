using Avalonia.Media.Imaging;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using PsViethoa.FpkgBuilder.App.Services;
using PsViethoa.FpkgBuilder.Core.Ps5;

namespace PsViethoa.FpkgBuilder.App.ViewModels;

/// <summary>Hàng có bìa của một game trên PS5: bìa chỉ tải khi hàng hiện ra lần đầu, và được trả khi hàng rời danh sách.</summary>
/// <param name="link">Máy có game này; null thì chỉ vẽ hộp trống.</param>
public abstract class CoverRow(ConsoleLink? link, string titleId) : ObservableObject
{
    private Bitmap? _cover;
    private bool _asked;
    private bool _isGone;

    public bool IsPs4 => titleId.StartsWith("CUSA", StringComparison.Ordinal);

    public Bitmap? Cover
    {
        get
        {
            if (!_asked && link != null)
            {
                _asked = true;
                _ = LoadAsync(link);
            }

            return _cover;
        }
    }

    /// <summary>Cùng game trên cùng máy.</summary>
    internal bool IsOf(ConsoleLink? from, string title) => link == from && titleId == title;

    private async Task LoadAsync(ConsoleLink from)
    {
        var cover = await RemoteImages.GetAsync(from, $"/user/appmeta/{titleId}/icon0.png", null, 160);
        if (_isGone)
        {
            cover?.Dispose();
        }
        else if (cover != null)
        {
            _cover = cover;
            OnPropertyChanged(nameof(Cover));
        }
    }

    /// <summary>Game không còn trong danh sách: trả bìa sau khi hàng đã rời màn hình (đang vẽ mà trả ngay thì ứng dụng văng).</summary>
    public void Leave()
    {
        _isGone = true;
        if (_cover is { } cover)
        {
            _cover = null;
            DispatcherTimer.RunOnce(cover.Dispose, TimeSpan.FromSeconds(1.5));
        }
    }
}
