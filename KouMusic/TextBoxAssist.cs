using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;

namespace KouMusic;

public static class TextBoxAssist
{
    public static readonly DependencyProperty PlaceholderProperty = DependencyProperty.RegisterAttached(
        "Placeholder", typeof(string), typeof(TextBoxAssist), new PropertyMetadata(""));

    public static void SetPlaceholder(DependencyObject element, string value) => element.SetValue(PlaceholderProperty, value);
    public static string GetPlaceholder(DependencyObject element) => (string)element.GetValue(PlaceholderProperty);
}

public sealed class NumericValidationRule : System.Windows.Controls.ValidationRule
{
    public override System.Windows.Controls.ValidationResult Validate(object value, System.Globalization.CultureInfo cultureInfo) =>
        int.TryParse(value as string, out var number) && number is >= 1 and <= 8
            ? System.Windows.Controls.ValidationResult.ValidResult
            : new System.Windows.Controls.ValidationResult(false, "请输入 1–8");
}
