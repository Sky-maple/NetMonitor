using System.Globalization;
using System.Windows.Data;

namespace NetMonitor.App.Converters;

/// <summary>
/// 枚举 ↔ RadioButton.IsChecked。
/// <para>
/// 用法：<c>IsChecked="{Binding SortMode, Converter={StaticResource EnumToBool}, ConverterParameter=Download}"</c>。
/// ConvertBack 只在勾选时回写（取消勾选返回 Binding.DoNothing），否则同一组单选框会互相把值置空。
/// </para>
/// </summary>
public sealed class EnumToBoolConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        if (value is null || parameter is not string expected)
        {
            return false;
        }

        return string.Equals(value.ToString(), expected, StringComparison.OrdinalIgnoreCase);
    }

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        if (value is not true || parameter is not string expected)
        {
            return Binding.DoNothing;
        }

        Type enumType = Nullable.GetUnderlyingType(targetType) ?? targetType;

        // 除了枚举，也支持 int（历史页的"最近 N 天"单选组）。
        if (enumType == typeof(int))
        {
            return int.TryParse(expected, out int number) ? number : Binding.DoNothing;
        }

        if (!enumType.IsEnum)
        {
            return Binding.DoNothing;
        }

        try
        {
            return Enum.Parse(enumType, expected, ignoreCase: true);
        }
        catch (ArgumentException)
        {
            return Binding.DoNothing;
        }
    }
}
