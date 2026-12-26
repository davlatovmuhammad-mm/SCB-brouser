using System.Windows;

namespace RestrictedBrowser.Views;

/// <summary>
/// Модальный запрос пароля администратора (вход в настройки, выход из приложения).
/// </summary>
public partial class AdminPasswordDialog : Window
{
    public AdminPasswordDialog()
    {
        InitializeComponent();
    }

    public AdminPasswordDialog(string title, string message, string confirmText)
        : this()
    {
        Title = title;
        TitleText.Text = title;
        MessageText.Text = message;
        ConfirmButton.Content = confirmText;
    }

    /// <summary>Введённый пароль (доступен после закрытия с результатом <c>true</c>).</summary>
    public string Password { get; private set; } = string.Empty;

    private void OkButton_Click(object sender, RoutedEventArgs e)
    {
        Password = PasswordInput.Password;
        PasswordInput.Clear();
        DialogResult = true;
    }
}
