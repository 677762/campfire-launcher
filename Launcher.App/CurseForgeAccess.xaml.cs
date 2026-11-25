using System.Diagnostics;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Windows;

namespace Campfire;

internal sealed class CurseForgeCredentials(string dataRoot)
{
    private readonly string path = Path.Combine(dataRoot, "设置", "CurseForge.key");

    internal string? Read()
    {
        string? value = Environment.GetEnvironmentVariable("CAMPFIRE_CURSEFORGE_API_KEY");
        if (CurseForgeMarket.IsKeyValid(value)) return value;
        try
        {
            if (!File.Exists(path)) return null;
            byte[] plain = ProtectedData.Unprotect(File.ReadAllBytes(path), null, DataProtectionScope.CurrentUser);
            try
            {
                value = Encoding.UTF8.GetString(plain);
                return CurseForgeMarket.IsKeyValid(value) ? value : null;
            }
            finally { CryptographicOperations.ZeroMemory(plain); }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or CryptographicException)
        {
            return null;
        }
    }

    internal void Save(string? key)
    {
        if (key is null) { File.Delete(path); return; }
        if (!CurseForgeMarket.IsKeyValid(key)) throw new ArgumentException("API 密钥格式有误。");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        string staging = path + "." + Guid.NewGuid().ToString("N") + ".part";
        byte[] plain = Encoding.UTF8.GetBytes(key);
        try
        {
            File.WriteAllBytes(staging, ProtectedData.Protect(plain, null, DataProtectionScope.CurrentUser));
            File.Move(staging, path, overwrite: true);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(plain);
            File.Delete(staging);
        }
    }
}

public partial class CurseForgeAccess : Window
{
    internal string? ApiKey { get; private set; }

    public CurseForgeAccess(bool hasKey)
    {
        InitializeComponent();
        RemoveKey.Visibility = hasKey ? Visibility.Visible : Visibility.Collapsed;
        Loaded += (_, _) => SecretBox.Focus();
    }

    private void Confirm(object sender, RoutedEventArgs e)
    {
        string key = SecretBox.Password.Trim();
        if (!CurseForgeMarket.IsKeyValid(key))
        {
            Message.Text = "请粘贴获批的 CurseForge API 密钥。";
            return;
        }
        ApiKey = key;
        SecretBox.Clear();
        DialogResult = true;
    }

    private void Remove(object sender, RoutedEventArgs e) => DialogResult = true;

    private void OpenHelp(object sender, RoutedEventArgs e)
    {
        try
        {
            Process.Start(new ProcessStartInfo("https://support.curseforge.com/support/solutions/articles/9000208346-about-the-curseforge-api-and-how-to-apply-for-a-key")
            {
                UseShellExecute = true
            });
        }
        catch (System.ComponentModel.Win32Exception)
        {
            Message.Text = "无法打开浏览器。可在 CurseForge 帮助中心搜索 API Key。";
        }
    }
}
