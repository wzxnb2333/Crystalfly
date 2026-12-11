using System.Buffers;
using System.Buffers.Text;
using System.Security.Cryptography;
using System.Text;

namespace Crystalfly.Core.Saves;

/// <summary>
/// Reads and writes Hollow Knight <c>user*.dat</c> save files.
/// File format: 22-byte header | Varint content length | Base64(AES-ECB-PKCS7(JSON)) | 0x0B footer.
/// </summary>
public static class SaveFileCodec
{
    private static readonly byte[] Header =
    [
        0x00, 0x01, 0x00, 0x00, 0x00, 0xFF, 0xFF, 0xFF, 0xFF, 0x01, 0x00,
        0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x06, 0x01, 0x00, 0x00, 0x00
    ];

    private const byte Footer = 0x0B;

    private static readonly byte[] Key = Encoding.UTF8.GetBytes("UKu52ePUBwetZ9wNX88o54dnfKRu0T1l");
    private static readonly UTF8Encoding StrictUtf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

    public static async Task<string> DecryptAsync(string path, CancellationToken cancellationToken = default)
    {
        var data = await File.ReadAllBytesAsync(path, cancellationToken);
        return Decrypt(data);
    }

    public static string Decrypt(byte[] data)
    {
        if (data.Length < Header.Length + 1 + 1)
        {
            throw new InvalidDataException("Save file is too short.");
        }

        for (var i = 0; i < Header.Length; i++)
        {
            if (data[i] != Header[i])
            {
                throw new InvalidDataException($"Save file header mismatch at byte {i}.");
            }
        }

        if (data[^1] != Footer)
        {
            throw new InvalidDataException("Save file footer mismatch.");
        }

        var offset = Header.Length;
        var contentLength = ReadVarint(data, ref offset);
        var available = data.Length - offset - 1; // exclude footer
        if (contentLength < 0 || contentLength != available)
        {
            throw new InvalidDataException(
                $"Save file content length {contentLength} exceeds available bytes {available}.");
        }

        var base64Span = data.AsSpan(offset, contentLength);
        var maxDecodedLength = Base64.GetMaxDecodedFromUtf8Length(contentLength);
        var rented = ArrayPool<byte>.Shared.Rent(maxDecodedLength);
        byte[]? fallbackEncrypted = null;
        try
        {
            ReadOnlySpan<byte> encryptedSpan;
            var status = Base64.DecodeFromUtf8(base64Span, rented, out _, out var bytesWritten);
            if (status == OperationStatus.Done)
            {
                encryptedSpan = rented.AsSpan(0, bytesWritten);
            }
            else
            {
                // Preserve Convert.FromBase64String whitespace tolerance and exact error mapping.
                var base64 = Encoding.ASCII.GetString(data, offset, contentLength);
                try
                {
                    fallbackEncrypted = Convert.FromBase64String(base64);
                    encryptedSpan = fallbackEncrypted;
                }
                catch (FormatException exception)
                {
                    throw new InvalidDataException("Save file content is not valid Base64.", exception);
                }
            }

            using var aes = Aes.Create();
            aes.Key = Key;
            var jsonBytes = aes.DecryptEcb(encryptedSpan, PaddingMode.PKCS7);
            return StrictUtf8.GetString(jsonBytes);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(rented);
        }
    }

    public static async Task EncryptAsync(string path, string json, CancellationToken cancellationToken = default)
    {
        var data = Encrypt(json);
        await File.WriteAllBytesAsync(path, data, cancellationToken);
    }

    public static byte[] Encrypt(string json)
    {
        var plainBytes = Encoding.UTF8.GetBytes(json);
        using var aes = Aes.Create();
        aes.Key = Key;
        var encrypted = aes.EncryptEcb(plainBytes, PaddingMode.PKCS7);
        var encodedLength = Base64.GetMaxEncodedToUtf8Length(encrypted.Length);
        Span<byte> varintBuffer = stackalloc byte[5];
        var varintLength = WriteVarint(encodedLength, varintBuffer);

        var result = new byte[Header.Length + varintLength + encodedLength + 1];
        Header.CopyTo(result, 0);
        varintBuffer[..varintLength].CopyTo(result.AsSpan(Header.Length));
        var status = Base64.EncodeToUtf8(encrypted, result.AsSpan(Header.Length + varintLength, encodedLength), out _, out var written);
        if (status != OperationStatus.Done || written != encodedLength)
        {
            throw new InvalidOperationException("Failed to encode save data to Base64.");
        }
        result[^1] = Footer;
        return result;
    }

    private static int ReadVarint(byte[] data, ref int offset)
    {
        var result = 0;
        var shift = 0;
        while (offset < data.Length)
        {
            var b = data[offset++];
            if (shift == 28 && (b & 0xF8) != 0) throw new InvalidDataException("Save file length overflows Int32.");
            result |= (b & 0x7F) << shift;
            if ((b & 0x80) == 0)
            {
                return result;
            }

            shift += 7;
            if (shift >= 35)
            {
                throw new InvalidDataException("Save file Varint is too long.");
            }
        }

        throw new InvalidDataException("Save file Varint is truncated.");
    }

    private static int WriteVarint(int value, Span<byte> buffer)
    {
        var index = 0;
        while (value > 0x7F)
        {
            buffer[index++] = (byte)((value & 0x7F) | 0x80);
            value >>= 7;
        }

        buffer[index++] = (byte)(value & 0x7F);
        return index;
    }
}
