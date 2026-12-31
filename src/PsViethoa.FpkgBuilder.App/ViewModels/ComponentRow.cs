using Avalonia.Media;
using PsViethoa.FpkgBuilder.Core.Services;

namespace PsViethoa.FpkgBuilder.App.ViewModels;

/// <summary>Một dòng trong ô "Thành phần & plugin": tên, mô tả tình trạng và chấm màu theo trạng thái.</summary>
public sealed class ComponentRow
{
    private static readonly IBrush OkBrush = new SolidColorBrush(Color.Parse("#34C759"));
    private static readonly IBrush WarningBrush = new SolidColorBrush(Color.Parse("#FF9500"));
    private static readonly IBrush MissingBrush = new SolidColorBrush(Color.Parse("#FF3B30"));
    private static readonly IBrush NotApplicableBrush = new SolidColorBrush(Color.Parse("#8E8E93"));

    public ComponentRow(ComponentStatus status)
    {
        Status = status;
    }

    public ComponentStatus Status { get; }

    public string Name => Status.Name;

    public string Detail => Status.Detail;

    public Geometry? Icon => Avalonia.Application.Current?.TryGetResource(Status.State == ComponentState.Ok ? "IconCheck" : "IconAlertCircle", null, out var icon) == true ? icon as Geometry : null;

    public IBrush Brush => Status.State switch
    {
        ComponentState.Ok => OkBrush,
        ComponentState.Warning => WarningBrush,
        ComponentState.Missing => MissingBrush,
        _ => NotApplicableBrush,
    };
}
