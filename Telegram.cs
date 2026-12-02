using System;
using System.Globalization;
using System.IO;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.Win32;

sealed class Telegram
{
    public bool Enabled;
    public string UserId = "";
    string protectedToken = "";
    public bool Configured { get { return protectedToken.Length > 0 && ValidId(UserId); } }

    public static Telegram Read(RegistryKey key)
    {
        return key == null ? new Telegram() : new Telegram {
            Enabled = Equals(key.GetValue("TelegramEnabled"), 1),
            UserId = key.GetValue("TelegramUserId", "") as string ?? "",
            protectedToken = key.GetValue("TelegramToken", "") as string ?? ""
        };
    }

    public Telegram Change(bool enabled, string id, string token, bool remove)
    {
        id = (id ?? "").Trim();
        token = (token ?? "").Trim();
        if (id.Length > 0 && !ValidId(id)) throw new ArgumentException("Укажи числовой Telegram User ID.");
        if (token.Length > 0 && !Regex.IsMatch(token, @"\A[0-9]{5,20}:[A-Za-z0-9_-]{20,100}\z"))
            throw new ArgumentException("Проверь формат токена BotFather.");
        var next = new Telegram {
            Enabled = enabled && !remove,
            UserId = id,
            protectedToken = remove ? "" : token.Length == 0 ? protectedToken :
                Convert.ToBase64String(ProtectedData.Protect(Encoding.UTF8.GetBytes(token), null, DataProtectionScope.CurrentUser))
        };
        if (next.Enabled && !next.Configured) throw new ArgumentException("Введи токен бота и Telegram User ID.");
        return next;
    }

    public void Save(RegistryKey key)
    {
        key.SetValue("TelegramEnabled", Enabled ? 1 : 0, RegistryValueKind.DWord);
        key.SetValue("TelegramUserId", UserId);
        if (protectedToken.Length == 0) key.DeleteValue("TelegramToken", false);
        else key.SetValue("TelegramToken", protectedToken);
    }

    static bool ValidId(string id)
    {
        long value;
        return long.TryParse(id, NumberStyles.None, CultureInfo.InvariantCulture, out value) && value > 0 &&
            value <= 4503599627370495L;
    }

    public void Send(string message)
    {
        if (!Configured) throw new InvalidOperationException();
        string token = Encoding.UTF8.GetString(ProtectedData.Unprotect(Convert.FromBase64String(protectedToken), null,
            DataProtectionScope.CurrentUser));
        ServicePointManager.SecurityProtocol |= SecurityProtocolType.Tls12;
        var request = (HttpWebRequest)WebRequest.Create("https://api.telegram.org/bot" + token + "/sendMessage");
        request.Method = "POST";
        request.AllowAutoRedirect = false;
        request.ContentType = "application/x-www-form-urlencoded; charset=utf-8";
        request.Timeout = request.ReadWriteTimeout = 7000;
        var body = Encoding.UTF8.GetBytes("chat_id=" + Uri.EscapeDataString(UserId) + "&text=" + Uri.EscapeDataString(message));
        request.ContentLength = body.Length;
        using (var stream = request.GetRequestStream()) stream.Write(body, 0, body.Length);
        using (var response = (HttpWebResponse)request.GetResponse())
            if (response.StatusCode != HttpStatusCode.OK) throw new IOException("Telegram rejected the message.");
    }
}
