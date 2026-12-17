using Foundation;
using Security;
using System.Security.Cryptography;
using System.Text;

namespace V380Cameras.App;

internal static class SecretProtector
{
    private static readonly Lazy<byte[]> Key = new(LoadKey);

    private static byte[] LoadKey()
    {
        using var item = new SecRecord(SecKind.GenericPassword)
        {
            Service = NSBundle.MainBundle.BundleIdentifier!,
            Account = "camera-storage-key"
        };
        using var found = SecKeyChain.QueryAsData(item, false, out var status);
        if (status == SecStatusCode.Success) return found!.ToArray();
        if (status != SecStatusCode.ItemNotFound) throw new InvalidOperationException(status.ToString());

        var key = RandomNumberGenerator.GetBytes(32);
        item.Accessible = SecAccessible.WhenUnlockedThisDeviceOnly;
        item.ValueData = NSData.FromArray(key);
        status = SecKeyChain.Add(item);
        if (status != SecStatusCode.Success) throw new InvalidOperationException(status.ToString());
        return key;
    }

    public static string Protect(string plaintext)
    {
        if (string.IsNullOrEmpty(plaintext)) return "";
        var bytes = Encoding.UTF8.GetBytes(plaintext);
        var data = new byte[28 + bytes.Length];
        RandomNumberGenerator.Fill(data.AsSpan(0, 12));
        using var aes = new AesGcm(Key.Value, 16);
        aes.Encrypt(data.AsSpan(0, 12), bytes, data.AsSpan(28), data.AsSpan(12, 16));
        return Convert.ToBase64String(data);
    }

    public static string Unprotect(string stored)
    {
        if (string.IsNullOrEmpty(stored)) return "";
        var data = Convert.FromBase64String(stored);
        var bytes = new byte[data.Length - 28];
        using var aes = new AesGcm(Key.Value, 16);
        aes.Decrypt(data.AsSpan(0, 12), data.AsSpan(28), data.AsSpan(12, 16), bytes);
        return Encoding.UTF8.GetString(bytes);
    }
}
