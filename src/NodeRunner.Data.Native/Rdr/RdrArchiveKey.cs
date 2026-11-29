using NodeRunner.Data.Native.Archives;
using NodeRunner.Data.Native.Gta4;

namespace NodeRunner.Data.Native.Rdr;

// Red Dead Redemption encrypts its archive tables like GTA IV (AES-256, 16 rounds), with its own key.
public static class RdrArchiveKey
{
    public static readonly string[] Executables = ["RDR.exe"];

    // Fingerprint of the key in the game's executable (the key itself is read from the user's own game).
    private const ulong QuickFingerprint = 0x8AA7B79E8493A9A4;
    private static readonly byte[] Sha256Fingerprint = Convert.FromHexString(
        "CBE0271EFF7A8A288039C3C99889ADEB329403A7FD8826ECC818A84CB4999FFB");

    public static Gta4Cipher? FromExecutable(ReadOnlySpan<byte> exe)
    {
        byte[]? key = AesKeyFinder.Find(exe, QuickFingerprint, Sha256Fingerprint);
        return key is null ? null : new Gta4Cipher(key);
    }
}
