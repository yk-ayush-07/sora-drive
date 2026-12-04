using System.Reflection;
using System.Security.Cryptography;

namespace SoraDrive.Crypto;

/// <summary>
/// Standard BIP39 24-word mnemonic encoder/decoder for 256-bit (32-byte) master keys.
/// </summary>
public static class Bip39Mnemonic
{
    private static readonly Lazy<string[]> WordListLazy = new(LoadWordList);

    public static IReadOnlyList<string> WordList => WordListLazy.Value;

    public static string Encode24Words(ReadOnlySpan<byte> masterKey)
    {
        if (masterKey.Length != 32)
            throw new ArgumentException("Master key must be 32 bytes (256 bits).", nameof(masterKey));

        byte[] hash = SHA256.HashData(masterKey);
        byte checksumByte = hash[0]; // 256 / 32 = 8 checksum bits

        // 256 + 8 = 264 bits = 24 words * 11 bits
        var words = new string[24];
        var wordList = WordListLazy.Value;

        for (int wordIndex = 0; wordIndex < 24; wordIndex++)
        {
            int bitStart = wordIndex * 11;
            int idx = 0;
            for (int b = 0; b < 11; b++)
            {
                int globalBit = bitStart + b;
                int byteVal = globalBit < 256
                    ? masterKey[globalBit / 8]
                    : checksumByte;
                int bitInByte = 7 - (globalBit % 8);
                int bit = (byteVal >> bitInByte) & 1;
                idx = (idx << 1) | bit;
            }
            words[wordIndex] = wordList[idx];
        }

        return string.Join(' ', words);
    }

    public static byte[] Decode24Words(string mnemonic)
    {
        if (string.IsNullOrWhiteSpace(mnemonic))
            throw new ArgumentException("Mnemonic cannot be empty.", nameof(mnemonic));

        string[] words = mnemonic.Trim().Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        if (words.Length != 24)
            throw new FormatException($"Expected 24 words, got {words.Length}.");

        var wordList = WordListLazy.Value;
        var indexLookup = new Dictionary<string, int>(2048, StringComparer.OrdinalIgnoreCase);
        for (int i = 0; i < wordList.Length; i++)
            indexLookup[wordList[i]] = i;

        byte[] key = new byte[32];
        byte checksumFromWords = 0;

        for (int wordIndex = 0; wordIndex < 24; wordIndex++)
        {
            if (!indexLookup.TryGetValue(words[wordIndex], out int idx))
                throw new FormatException($"Unknown BIP39 word '{words[wordIndex]}'.");

            int bitStart = wordIndex * 11;
            for (int b = 0; b < 11; b++)
            {
                int globalBit = bitStart + b;
                int bit = (idx >> (10 - b)) & 1;
                if (bit == 1)
                {
                    if (globalBit < 256)
                        key[globalBit / 8] |= (byte)(1 << (7 - (globalBit % 8)));
                    else
                        checksumFromWords |= (byte)(1 << (7 - (globalBit % 8)));
                }
            }
        }

        byte expectedChecksum = SHA256.HashData(key)[0];
        if (checksumFromWords != expectedChecksum)
            throw new InvalidDataException("BIP39 recovery phrase checksum mismatch.");

        return key;
    }

    private static string[] LoadWordList()
    {
        var assembly = Assembly.GetExecutingAssembly();
        string resourceName = assembly.GetManifestResourceNames()
            .First(n => n.EndsWith("bip39-english.txt", StringComparison.OrdinalIgnoreCase));

        using var stream = assembly.GetManifestResourceStream(resourceName)!;
        using var reader = new StreamReader(stream);

        var list = new List<string>(2048);
        while (reader.ReadLine() is { } line)
        {
            string trimmed = line.Trim();
            if (!string.IsNullOrEmpty(trimmed))
                list.Add(trimmed);
        }

        if (list.Count != 2048)
            throw new InvalidOperationException($"Expected 2048 BIP39 words, loaded {list.Count}.");

        return list.ToArray();
    }
}
