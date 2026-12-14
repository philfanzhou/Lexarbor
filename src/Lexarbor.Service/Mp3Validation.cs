namespace Lexarbor.Service;

public static class Mp3Validation
{
    private const int Id3PrefixLength = 3;
    private const int Id3HeaderLength = 10;
    private const byte Id3MinimumVersion = 2;
    private const byte Id3Version4 = 4;
    private const byte Id3MaxByte = 255;
    private const byte Id3SizeByteLimit = 128;
    private const byte Id3FooterFlag = 16;
    private const int Id3FooterLength = 10;
    private const int TrailingTagLength = 128;
    private const int TagMarkerLength = 3;
    private const int FrameHeaderLength = 4;
    private const byte FrameSyncByte = 255;
    private const byte FrameSyncMask = 224;
    private const byte FieldMask = 3;
    private const byte ReservedVersion = 1;
    private const byte Mpeg1Version = 3;
    private const byte Mpeg2Version = 2;
    private const byte Layer3 = 1;
    private const byte ReservedBitrateIndex = 0;
    private const byte InvalidBitrateIndex = 15;
    private const byte ReservedRateIndex = 3;
    private const byte ReservedEmphasisBits = 2;
    private const byte FramePaddingMask = 1;
    private const int Mpeg1FrameLengthFactor = 144000;
    private const int Mpeg2FrameLengthFactor = 72000;
    private const int Mpeg1RateDivisor = 1;
    private const int Mpeg2RateDivisor = 2;
    private const int Mpeg25RateDivisor = 4;
    private const int MinimumFrameLength = 24;
    private const int MinimumFrameCount = 2;

    private static readonly int[] Rates = [44100, 48000, 32000];
    private static readonly int[] Mpeg1Bitrates = [0, 32, 40, 48, 56, 64, 80, 96, 112, 128, 160, 192, 224, 256, 320];
    private static readonly int[] Mpeg2Bitrates = [0, 8, 16, 24, 32, 40, 48, 56, 64, 80, 96, 112, 128, 144, 160];
    /// <summary>Require a bounded ID3 header followed by complete MPEG Layer III frames; filenames and MIME do not prove audio.</summary>
    public static bool IsValid(ReadOnlySpan<byte> bytes)
    {
        var offset = 0;
        if (bytes.Length >= Id3PrefixLength && bytes[..Id3PrefixLength].SequenceEqual("ID3"u8))
        {
            if (bytes.Length < Id3HeaderLength || bytes[3] is < Id3MinimumVersion or > Id3Version4 || bytes[4] == Id3MaxByte || (bytes[6] | bytes[7] | bytes[8] | bytes[9]) >= Id3SizeByteLimit) return false;
            offset = Id3HeaderLength + (bytes[6] << 21 | bytes[7] << 14 | bytes[8] << 7 | bytes[9]);
            if (bytes[3] == Id3Version4 && (bytes[5] & Id3FooterFlag) != 0) offset += Id3FooterLength;
            if (offset > bytes.Length) return false;
        }
        var frames = 0;
        int? firstVersion = null, firstRate = null;
        while (offset < bytes.Length)
        {
            if (bytes.Length - offset == TrailingTagLength && bytes.Slice(offset, TagMarkerLength).SequenceEqual("TAG"u8)) break;
            if (bytes.Length - offset < FrameHeaderLength || bytes[offset] != FrameSyncByte || (bytes[offset + 1] & FrameSyncMask) != FrameSyncMask) return false;
            var version = (bytes[offset + 1] >> 3) & FieldMask;
            var layer = (bytes[offset + 1] >> 1) & FieldMask;
            var bitrateIndex = bytes[offset + 2] >> 4;
            var rateIndex = (bytes[offset + 2] >> 2) & FieldMask;
            if (version == ReservedVersion || layer != Layer3 || bitrateIndex is ReservedBitrateIndex or InvalidBitrateIndex || rateIndex == ReservedRateIndex || (bytes[offset + 3] & FieldMask) == ReservedEmphasisBits) return false;
            var bitrates = version == Mpeg1Version ? Mpeg1Bitrates : Mpeg2Bitrates;
            var rate = Rates[rateIndex] / (version == Mpeg1Version ? Mpeg1RateDivisor : version == Mpeg2Version ? Mpeg2RateDivisor : Mpeg25RateDivisor);
            var length = (version == Mpeg1Version ? Mpeg1FrameLengthFactor : Mpeg2FrameLengthFactor) * bitrates[bitrateIndex] / rate + ((bytes[offset + 2] >> 1) & FramePaddingMask);
            if (length < MinimumFrameLength || length > bytes.Length - offset || (firstVersion != null && (firstVersion != version || firstRate != rate))) return false;
            firstVersion = version; firstRate = rate;
            offset += length; frames++;
        }
        return frames >= MinimumFrameCount;
    }
}
