using System.Globalization;
using System.Numerics;
using System.Security.Cryptography;
using System.Text;

namespace KouMusic.Services;

internal static class NetEaseCrypto
{
    private const string Nonce = "0CoJUm6Qyw8W8jud";
    private const string PublicKey = "010001";
    private const string Modulus = "00e0b509f6259df8642dbc35662901477df22677ec152b5ff68ace615bb7b725152b3ab17a876aea8a5aa76d2e417629ec4ee341f56135fccf695280104e0312ecbda92557c93870114af6c9d05c4f7f0c3685b7a46bee255932575cce10b424d813cfe4875d3e82047b97ddef52741d546b8e289dc6935b3ece0462db0a22b8e7";
    private const string EapiKey = "e82ckenh8dichen8";
    private static readonly char[] RandomChars = "abcdefghijklmnopqrstuvwxyzABCDEFGHIJKLMNOPQRSTUVWXYZ0123456789".ToCharArray();

    public static Dictionary<string, string> Weapi(object payload)
    {
        var json = System.Text.Json.JsonSerializer.Serialize(payload);
        var secret = RandomNumberGenerator.GetString(RandomChars, 16);
        return new Dictionary<string, string>
        {
            ["params"] = AesCbc(AesCbc(json, Nonce), secret),
            ["encSecKey"] = Rsa(secret)
        };
    }

    public static Dictionary<string, string> Eapi(string path, object payload)
    {
        var json = System.Text.Json.JsonSerializer.Serialize(payload);
        var digest = Convert.ToHexString(MD5.HashData(Encoding.UTF8.GetBytes(
            $"nobody{path}use{json}md5forencrypt"))).ToLowerInvariant();
        var message = $"{path}-36cd479b6b5-{json}-36cd479b6b5-{digest}";
        using var aes = Aes.Create();
        aes.Key = Encoding.ASCII.GetBytes(EapiKey);
        aes.Mode = CipherMode.ECB;
        aes.Padding = PaddingMode.PKCS7;
        var encrypted = EncryptEcb(aes, Encoding.UTF8.GetBytes(message));
        return new Dictionary<string, string> { ["params"] = Convert.ToHexString(encrypted) };
    }

    private static byte[] EncryptEcb(Aes aes, byte[] data)
    {
        using var encryptor = aes.CreateEncryptor();
        return encryptor.TransformFinalBlock(data, 0, data.Length);
    }

    private static string AesCbc(string text, string key)
    {
        using var aes = Aes.Create();
        aes.Key = Encoding.ASCII.GetBytes(key);
        aes.IV = Encoding.ASCII.GetBytes("0102030405060708");
        aes.Mode = CipherMode.CBC;
        aes.Padding = PaddingMode.PKCS7;
        using var encryptor = aes.CreateEncryptor();
        var data = Encoding.UTF8.GetBytes(text);
        return Convert.ToBase64String(encryptor.TransformFinalBlock(data, 0, data.Length));
    }

    private static string Rsa(string secret)
    {
        var reversed = new string(secret.Reverse().ToArray());
        var textHex = Convert.ToHexString(Encoding.UTF8.GetBytes(reversed));
        var clear = BigInteger.Parse("0" + textHex, NumberStyles.AllowHexSpecifier);
        var exponent = BigInteger.Parse("0" + PublicKey, NumberStyles.AllowHexSpecifier);
        var modulus = BigInteger.Parse("0" + Modulus.TrimStart('0'), NumberStyles.AllowHexSpecifier);
        return BigInteger.ModPow(clear, exponent, modulus).ToString("x256");
    }
}
