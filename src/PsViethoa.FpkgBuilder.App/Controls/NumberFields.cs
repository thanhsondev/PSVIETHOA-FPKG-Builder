using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;

namespace PsViethoa.FpkgBuilder.App.Controls;

/// <summary>
/// Mọi ô số của ứng dụng: xoá hết chữ rồi rời ô thì con số trước đó trở lại. Để trống thì ô không nói gì cả, trong khi thiết lập vẫn mang một giá trị nào đó mà người dùng không thấy.
/// Ô có chữ gợi ý (<see cref="NumericUpDown.Watermark"/>) thì trống là một lựa chọn, để yên.
/// </summary>
public static class NumberFields
{
    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<NumericUpDown, object> Last = [];

    public static void Install()
    {
        NumericUpDown.ValueProperty.Changed.AddClassHandler<NumericUpDown>((box, change) =>
        {
            if (change.GetNewValue<decimal?>() == null && change.GetOldValue<decimal?>() is { } before)
            {
                Last.AddOrUpdate(box, before);
            }
        });
        // Ô vừa bị xoá trắng để gõ số khác mà thiết lập là số nguyên: Avalonia hiện cả câu "System.InvalidCastException…" vào giữa hàng.
        DataValidationErrors.ErrorsProperty.Changed.AddClassHandler<NumericUpDown>((box, change) =>
        {
            if (box.Value == null && change.NewValue != null)
            {
                DataValidationErrors.ClearErrors(box);
            }
        });
        InputElement.LostFocusEvent.AddClassHandler<NumericUpDown>((box, _) =>
        {
            if (box.Value == null && string.IsNullOrEmpty(box.Watermark) && Last.TryGetValue(box, out var before))
            {
                box.SetCurrentValue(NumericUpDown.ValueProperty, (decimal)before);
            }
        });
    }
}
