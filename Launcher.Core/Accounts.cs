using CmlLib.Core.Auth;
using CmlLib.Core.Auth.Microsoft;
using CmlLib.Core.Auth.Microsoft.Sessions;
using XboxAuthNet.Game.Accounts;
using XboxAuthNet.Game.Msal;
using XboxAuthNet.Game.Msal.OAuth;

namespace Campfire;

public static class Accounts
{
    public static bool IsOfflineName(string name) =>
        name.Length is >= 3 and <= 16 && name.All(c => char.IsAsciiLetterOrDigit(c) || c == '_');

    public static MSession SignInOffline(string name)
    {
        if (!IsOfflineName(name)) throw new ArgumentException("玩家名使用 3 至 16 个英文字母、数字或下划线。");
        // Match the UUID Java servers derive for an offline player name.
        var uuidBytes = System.Security.Cryptography.MD5.HashData(System.Text.Encoding.UTF8.GetBytes("OfflinePlayer:" + name));
        uuidBytes[6] = (byte)((uuidBytes[6] & 0x0F) | 0x30);
        uuidBytes[8] = (byte)((uuidBytes[8] & 0x3F) | 0x80);
        var session = MSession.CreateOfflineSession(name);
        session.UUID = new Guid(uuidBytes, bigEndian: true).ToString("N");
        return session;
    }

    public static async Task<MSession> SignInAsync(string clientId, CancellationToken token)
    {
        if (!Guid.TryParse(clientId, out _)) throw new ArgumentException("请输入已获 Mojang 批准的应用 ID。");
        var app = MsalClientHelper.BuildApplication(clientId);
        var login = new JELoginHandlerBuilder()
            .WithOAuthProvider(new MsalCodeFlowProvider(app))
            .WithAccountManager(new InMemoryXboxGameAccountManager(JEGameAccount.FromSessionStorage))
            .Build();
        return await login.AuthenticateInteractively(cancellationToken: token);
    }
}
