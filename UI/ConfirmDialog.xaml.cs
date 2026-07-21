using System.Windows;

namespace NetSentry.UI;

/// <summary>带勾选二级确认的对话框：不勾选"我已确认"则"确定"按钮禁用，防止误触。</summary>
public partial class ConfirmDialog : Window
{
    public ConfirmDialog(string title, string body, string checkLabel, Window? owner)
    {
        InitializeComponent();
        Owner = owner;
        TitleText.Text = title;
        BodyText.Text = body;
        CheckLabel.Text = checkLabel;
    }

    /// <summary>弹出并返回用户是否确认执行。</summary>
    public static bool Ask(string title, string body, string checkLabel, Window? owner) =>
        new ConfirmDialog(title, body, checkLabel, owner).ShowDialog() == true;

    private void ConfirmCheck_Changed(object sender, RoutedEventArgs e) =>
        OkButton.IsEnabled = ConfirmCheck.IsChecked == true;

    private void Ok_Click(object sender, RoutedEventArgs e) { DialogResult = true; Close(); }
    private void Cancel_Click(object sender, RoutedEventArgs e) { DialogResult = false; Close(); }
}
