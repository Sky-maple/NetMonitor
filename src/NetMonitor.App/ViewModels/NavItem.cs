namespace NetMonitor.App.ViewModels;

/// <summary>左侧导航项。Glyph 用 Segoe MDL2 Assets 的字符。</summary>
public sealed record NavItem(string Title, string Glyph, ViewModelBase Page);
