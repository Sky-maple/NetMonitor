// 项目同时启用 WPF 与 WinForms（仅为使用 NotifyIcon），两者有若干同名类型。
// 全局别名让 WPF 类型优先，避免每处都写一长串全限定名。
global using Application = System.Windows.Application;
global using MessageBox = System.Windows.MessageBox;
global using UserControl = System.Windows.Controls.UserControl;
global using Binding = System.Windows.Data.Binding;
