using System;
using System.Buffers.Binary;
using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Unison.Client;

/// <summary>The services a server pushes notifications through, to devices where the Studio is not running.</summary>
public static class PushServices
{
    /// <summary>Apple's push service, for the Studio on iPhone and iPad.</summary>
    public const string Apple = "apns";

    /// <summary>Firebase Cloud Messaging, for the Studio on Android.</summary>
    public const string Firebase = "fcm";

    /// <summary>Web Push (RFC 8030), for the Studio in a browser: the service is the browser's own.</summary>
    public const string Web = "webpush";
}

/// <summary>Which runs a device is told about.</summary>
public static class PushRuns
{
    /// <summary>The runs the person submitted.</summary>
    public const string Mine = "mine";

    /// <summary>Every run.</summary>
    public const string All = "all";
}

/// <summary>A device to push notifications to, as it registered with a server.</summary>
/// <param name="Device">What names the device, made by the Studio there; registering again with it replaces the registration.</param>
/// <param name="Service">The service that delivers to it: one of <see cref="PushServices"/>.</param>
/// <param name="Token">The device's token with that service; for Web Push, the endpoint the browser gave.</param>
/// <param name="Key">The device's P-256 public key, uncompressed, in base64url: only the device can read what is sent.</param>
/// <param name="Secret">The device's 16-byte authentication secret, in base64url.</param>
/// <param name="Runs">Which runs it is told about: one of <see cref="PushRuns"/>.</param>
/// <param name="Name">The device's name, for the person to recognise it.</param>
public sealed record PushRegistration(
    string Device,
    string Service,
    string Token,
    string Key,
    string Secret,
    string Runs = PushRuns.Mine,
    string Name = ""
);

/// <summary>What a server can push through, for the Studio to register for.</summary>
/// <param name="WebKey">
/// The server's application key for Web Push (VAPID), its P-256 public key in base64url, which a browser subscribes with.
/// </param>
/// <param name="Apple">Whether it pushes to iPhones and iPads: its Apple key is set up.</param>
/// <param name="Firebase">Whether it pushes to Android: its Firebase account is set up.</param>
public sealed record PushSetup(string WebKey, bool Apple, bool Firebase);

/// <summary>A notification, as a device shows it once it has read what was pushed.</summary>
/// <param name="Title">Its title.</param>
/// <param name="Body">What it says.</param>
/// <param name="Open">What opening it shows, such as <c>run/20261127-101500-a1b2c3</c>.</param>
/// <param name="Tag">What it replaces: a newer notification with the same tag takes the place of an older one.</param>
/// <param name="Kind"><c>success</c>, <c>failure</c> or <c>info</c>.</param>
public sealed record PushNotice(string Title, string Body, string Open, string Tag, string Kind = "info")
{
    /// <summary>The notice of a run that ended: how it went, where, and what opening it shows.</summary>
    public static PushNotice Ended(ServerRun run)
    {
        string where = run.Setup is { Length: > 0 } setup ? setup : "the server";
        string tests = run.Tests == 1 ? "1 test" : $"{run.Tests} tests";
        (string title, string body, string kind) = run.State switch
        {
            "Passed" => ($"{run.Name} passed", $"{tests} on {where}", "success"),
            "Failed" => ($"{run.Name} failed", run.Message is { Length: > 0 } why ? why : $"On {where}", "failure"),
            "Cancelled" => ($"{run.Name} stopped", run.Message is { Length: > 0 } who ? who : $"On {where}", "info"),
            _ => ($"{run.Name}: {run.State}", run.Message is { Length: > 0 } what ? what : $"On {where}", "failure"),
        };
        return new PushNotice(title, Shorten(body, 300), "run/" + run.Id, "run-" + run.Id, kind);
    }

    private static string Shorten(string text, int most) => text.Length <= most ? text : text[..(most - 1)] + "…";
}

/// <summary>
/// The encryption of Web Push (RFC 8291, <c>aes128gcm</c> of RFC 8188), used for every service: the server encrypts to
/// the device's public key, and only the device reads what Apple, Google or the browser's service carry.
/// </summary>
[UnsupportedOSPlatform("browser")]
public static class PushCrypto
{
    /// <summary>The size every message is padded to before it is encrypted, so that its length says nothing.</summary>
    public const int PaddedSize = 1024;

    private const int RecordSize = 4096;

    /// <summary>A new key pair and secret for a device: the private key in base64url, the public key and the secret to register.</summary>
    public static (string PrivateKey, string PublicKey, string Secret) NewKeys()
    {
        using ECDiffieHellman key = ECDiffieHellman.Create(ECCurve.NamedCurves.nistP256);
        ECParameters parameters = key.ExportParameters(true);
        return (Base64Url(parameters.D!), Base64Url(Uncompressed(parameters.Q)), Base64Url(RandomNumberGenerator.GetBytes(16)));
    }

    /// <summary>Encrypts a notice to a device's key and secret.</summary>
    public static byte[] Encrypt(PushNotice notice, string key, string secret) =>
        Encrypt(JsonSerializer.SerializeToUtf8Bytes(notice, ClientJson.Default.PushNotice), FromBase64Url(key), FromBase64Url(secret));

    /// <summary>Reads a notice encrypted to a device, with its keys.</summary>
    public static PushNotice Decrypt(byte[] message, string privateKey, string publicKey, string secret) =>
        JsonSerializer.Deserialize(
            Decrypt(message, FromBase64Url(privateKey), FromBase64Url(publicKey), FromBase64Url(secret)),
            ClientJson.Default.PushNotice
        ) ?? throw new CryptographicException("The message holds no notice.");

    /// <summary>Encrypts bytes to a device's public key and secret, padded to <see cref="PaddedSize"/>.</summary>
    public static byte[] Encrypt(byte[] plaintext, byte[] devicePublic, byte[] secret, byte[]? salt = null, ECParameters? serverKey = null)
    {
        using ECDiffieHellman server = serverKey is { } given
            ? ECDiffieHellman.Create(given)
            : ECDiffieHellman.Create(ECCurve.NamedCurves.nistP256);
        byte[] serverPublic = Uncompressed(server.ExportParameters(false).Q);
        salt ??= RandomNumberGenerator.GetBytes(16);
        (byte[] contentKey, byte[] nonce) = Keys(server, devicePublic, serverPublic, devicePublic, secret, salt);

        // The one record: the message, the delimiter of a last record, then zeros up to the padded size.
        byte[] record = new byte[Math.Max(plaintext.Length + 1, PaddedSize)];
        plaintext.CopyTo(record, 0);
        record[plaintext.Length] = 2;
        byte[] message = new byte[16 + 4 + 1 + serverPublic.Length + record.Length + 16];
        salt.CopyTo(message, 0);
        BinaryPrimitives.WriteUInt32BigEndian(message.AsSpan(16), RecordSize);
        message[20] = (byte)serverPublic.Length;
        serverPublic.CopyTo(message, 21);
        int at = 21 + serverPublic.Length;
        using AesGcm aes = new(contentKey, 16);
        aes.Encrypt(nonce, record, message.AsSpan(at, record.Length), message.AsSpan(at + record.Length, 16));
        return message;
    }

    /// <summary>Reads bytes encrypted to a device: its private key, its public key and its secret.</summary>
    public static byte[] Decrypt(byte[] message, byte[] devicePrivate, byte[] devicePublic, byte[] secret)
    {
        if (message.Length < 21 + 16)
            throw new CryptographicException("The message is too short.");
        byte[] salt = message[..16];
        int keyLength = message[20];
        byte[] serverPublic = message[21..(21 + keyLength)];
        int at = 21 + keyLength;
        using ECDiffieHellman device = ECDiffieHellman.Create(
            new ECParameters
            {
                Curve = ECCurve.NamedCurves.nistP256,
                D = devicePrivate,
                Q = Point(devicePublic),
            }
        );
        (byte[] contentKey, byte[] nonce) = Keys(device, serverPublic, serverPublic, devicePublic, secret, salt);
        byte[] record = new byte[message.Length - at - 16];
        using AesGcm aes = new(contentKey, 16);
        aes.Decrypt(nonce, message.AsSpan(at, record.Length), message.AsSpan(message.Length - 16), record);
        int end = Array.LastIndexOf(record, (byte)2);
        if (end < 0 || record.AsSpan(end + 1).IndexOfAnyExcept((byte)0) >= 0)
            throw new CryptographicException("The message has no end of its last record.");
        return record[..end];
    }

    /// <summary>The content key and nonce (RFC 8291 section 3.4), from this end's key and the other end's public key.</summary>
    private static (byte[] ContentKey, byte[] Nonce) Keys(
        ECDiffieHellman own,
        byte[] otherPublic,
        byte[] serverPublic,
        byte[] devicePublic,
        byte[] secret,
        byte[] salt
    )
    {
        using ECDiffieHellman other = ECDiffieHellman.Create(
            new ECParameters { Curve = ECCurve.NamedCurves.nistP256, Q = Point(otherPublic) }
        );
        byte[] shared = own.DeriveRawSecretAgreement(other.PublicKey);
        byte[] info = [.. "WebPush: info\0"u8, .. devicePublic, .. serverPublic];
        byte[] inputKey = HKDF.DeriveKey(HashAlgorithmName.SHA256, shared, 32, secret, info);
        byte[] pseudoRandom = HKDF.Extract(HashAlgorithmName.SHA256, inputKey, salt);
        return (
            HKDF.Expand(HashAlgorithmName.SHA256, pseudoRandom, 16, "Content-Encoding: aes128gcm\0"u8.ToArray()),
            HKDF.Expand(HashAlgorithmName.SHA256, pseudoRandom, 12, "Content-Encoding: nonce\0"u8.ToArray())
        );
    }

    /// <summary>A P-256 point as 65 bytes: 4, then x and y.</summary>
    public static byte[] Uncompressed(ECPoint point) => [4, .. point.X!, .. point.Y!];

    private static ECPoint Point(byte[] uncompressed) =>
        uncompressed.Length == 65 && uncompressed[0] == 4
            ? new ECPoint { X = uncompressed[1..33], Y = uncompressed[33..] }
            : throw new CryptographicException("The key is not an uncompressed P-256 point.");

    /// <summary>Bytes as base64url without padding, as Web Push writes keys.</summary>
    public static string Base64Url(ReadOnlySpan<byte> bytes) =>
        Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    /// <summary>Reads base64url, with or without padding.</summary>
    public static byte[] FromBase64Url(string text)
    {
        string plain = text.Replace('-', '+').Replace('_', '/');
        return Convert.FromBase64String(plain.PadRight(plain.Length + (4 - plain.Length % 4) % 4, '='));
    }

    /// <summary>Text as base64url of its UTF-8.</summary>
    public static string Base64Url(string text) => Base64Url(Encoding.UTF8.GetBytes(text));
}
