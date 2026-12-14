using VerifiedXCore.Models;
using VerifiedXCore.Models.SmartContracts;

namespace VerifiedXCore.Utilities
{
    /// <summary>
    /// A token's icon (TokenFeature.TokenImageBase), which wallets draw for every holder of the token: empty, or the
    /// base64 of a PNG or JPEG image of at most <see cref="MaxBytes"/> bytes and <see cref="MaxSide"/> pixels a side,
    /// optionally behind a <c>data:image/png;base64,</c> or <c>data:image/jpeg;base64,</c> prefix that names the same
    /// type. The bytes are checked for the format's signature and walked through its structure, so an image of any other
    /// format, or bytes that only start like a PNG or JPEG, are not taken for one. Reads nothing but its argument.
    /// </summary>
    public static class TokenIconFormat
    {
        /// <summary>
        /// The largest icon, decoded. Every wallet that deploys a token sends a 64 by 64 pixel PNG: at most 16,384 bytes of
        /// pixels, which PNG stores in at most about 16.7 KB, and Core's default icon is 6,397 bytes. 20 KB is above both.
        /// The 30 KB transaction cap already holds an image's incompressible bytes to about 17 KB; this cap also bounds bytes
        /// that compress well, such as padding or metadata.
        /// </summary>
        public const int MaxBytes = 20 * 1024;

        /// <summary>The widest and tallest icon, in pixels. Wallets draw icons at 64 pixels or less.</summary>
        public const int MaxSide = 1024;

        private const int MaxBase64Length = (MaxBytes + 2) / 3 * 4;
        private static readonly char[] EdgeSpace = { ' ', '\t', '\r', '\n' };
        private static readonly byte[] PngSignature = { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A };

        private enum Kind { None, Png, Jpeg }

        /// <summary>Null when <paramref name="icon"/> is an icon a wallet may draw (or is empty), else why it is not.</summary>
        public static string? Refusal(string? icon)
        {
            if (string.IsNullOrWhiteSpace(icon))
                return null;

            var text = icon.Trim(EdgeSpace);
            var declared = Kind.None;
            if (text.StartsWith("data:", StringComparison.OrdinalIgnoreCase))
            {
                var comma = text.IndexOf(',');
                var prefix = comma < 0 ? text : text.Substring(0, comma + 1);
                if (prefix.Equals("data:image/png;base64,", StringComparison.OrdinalIgnoreCase))
                    declared = Kind.Png;
                else if (prefix.Equals("data:image/jpeg;base64,", StringComparison.OrdinalIgnoreCase)
                         || prefix.Equals("data:image/jpg;base64,", StringComparison.OrdinalIgnoreCase))
                    declared = Kind.Jpeg;
                else
                    return "A token's icon must be a PNG or JPEG image.";
                text = text.Substring(comma + 1);
            }

            if (text.Length > MaxBase64Length)
                return $"A token's icon is at most {MaxBytes} bytes.";

            var buffer = new byte[MaxBytes + 3];
            if (!Convert.TryFromBase64String(text, buffer, out var length))
                return "A token's icon must be base64.";
            if (length > MaxBytes)
                return $"A token's icon is at most {MaxBytes} bytes.";

            var bytes = new ReadOnlySpan<byte>(buffer, 0, length);
            var actual = IsPng(bytes) ? Kind.Png : IsJpeg(bytes) ? Kind.Jpeg : Kind.None;
            if (actual == Kind.None)
                return $"A token's icon must be a whole PNG or JPEG image of at most {MaxSide} pixels a side.";
            if (declared != Kind.None && declared != actual)
                return "A token's icon must be the image type its data: prefix names.";
            return null;
        }

        /// <summary>
        /// Null when every token icon in a contract, as a body was read (SmartContractMain.GenerateSmartContractInMemory),
        /// passes <see cref="Refusal"/>, else why one does not. A body that could not be read gives no reader a token icon.
        /// </summary>
        public static string? ContractRefusal(SmartContractMain? contract)
        {
            foreach (var feature in contract?.Features ?? new List<SmartContractFeatures>())
            {
                if (feature?.FeatureName == FeatureName.Token && feature.FeatureFeatures is TokenFeature token && Refusal(token.TokenImageBase) is { } refusal)
                    return refusal;
            }
            return null;
        }

        /// <summary>
        /// Blanks, in a contract read for a wallet, every token icon a wallet may not draw (<see cref="Refusal"/>). Tokens
        /// deployed before the icon rule keep whatever bytes their deployer wrote; this keeps them from a wallet.
        /// </summary>
        public static void BlankUndrawableIcons(SmartContractMain? contract)
        {
            if (contract?.Features == null)
                return;
            foreach (var feature in contract.Features)
            {
                if (feature?.FeatureName == FeatureName.Token && feature.FeatureFeatures is TokenFeature token && Refusal(token.TokenImageBase) != null)
                    token.TokenImageBase = null;
            }
        }

        // A PNG: the signature, an IHDR chunk first, image data (an IDAT chunk that is not empty), and an empty IEND chunk that ends the bytes;
        // every chunk's length within the bytes and its type four ASCII letters.
        private static bool IsPng(ReadOnlySpan<byte> b)
        {
            if (b.Length < PngSignature.Length || !b.Slice(0, PngSignature.Length).SequenceEqual(PngSignature))
                return false;
            var pos = PngSignature.Length;
            var first = true;
            var sawData = false;
            while (b.Length - pos >= 12)
            {
                var chunkLength = ReadUInt32(b, pos);
                if (chunkLength > (uint)(b.Length - pos - 12))
                    return false;
                var type = b.Slice(pos + 4, 4);
                foreach (var c in type)
                    if (!((c >= (byte)'A' && c <= (byte)'Z') || (c >= (byte)'a' && c <= (byte)'z')))
                        return false;
                if (first)
                {
                    if (!IsType(type, "IHDR") || chunkLength != 13)
                        return false;
                    var width = ReadUInt32(b, pos + 8);
                    var height = ReadUInt32(b, pos + 12);
                    if (width == 0 || height == 0 || width > MaxSide || height > MaxSide)
                        return false;
                    if (!IsPngHeader(b[pos + 16], b[pos + 17], b[pos + 18], b[pos + 19], b[pos + 20]))
                        return false;
                    first = false;
                }
                else if (IsType(type, "IHDR"))
                    return false;
                if (IsType(type, "IDAT") && chunkLength > 0)
                    sawData = true;
                if (IsType(type, "IEND"))
                    return chunkLength == 0 && sawData && pos + 12 == b.Length;
                pos += 12 + (int)chunkLength;
            }
            return false;
        }

        // A JPEG: SOI, then marker segments each with its length within the bytes, a frame header (SOF) with a size and 1 to
        // 4 components before the first scan (SOS), each scan's header naming 1 to 4 components and followed by data that is
        // read through to the next marker, and EOI as the last two bytes.
        private static bool IsJpeg(ReadOnlySpan<byte> b)
        {
            if (b.Length < 4 || b[0] != 0xFF || b[1] != 0xD8 || b[^2] != 0xFF || b[^1] != 0xD9)
                return false;
            var pos = 2;
            var sawFrame = false;
            while (true)
            {
                if (pos >= b.Length || b[pos] != 0xFF)
                    return false;
                while (pos < b.Length && b[pos] == 0xFF)
                    pos++; // fill bytes before a marker
                if (b.Length - pos < 3)
                    return false;
                var marker = b[pos];
                pos++;
                // Before the first scan every marker carries a length; SOI, EOI, RST and TEM do not, and do not belong here.
                if (marker == 0x00 || marker == 0x01 || marker == 0xD8 || marker == 0xD9 || (marker >= 0xD0 && marker <= 0xD7))
                    return false;
                var segmentLength = (b[pos] << 8) | b[pos + 1];
                if (segmentLength < 2 || segmentLength > b.Length - pos)
                    return false;
                var isFrame = marker >= 0xC0 && marker <= 0xCF && marker != 0xC4 && marker != 0xC8 && marker != 0xCC;
                if (isFrame)
                {
                    if (segmentLength < 8)
                        return false;
                    var frameComponents = b[pos + 7];
                    if (frameComponents < 1 || frameComponents > 4 || segmentLength != 8 + 3 * frameComponents)
                        return false;
                    var height = (b[pos + 3] << 8) | b[pos + 4];
                    var width = (b[pos + 5] << 8) | b[pos + 6];
                    if (width == 0 || height == 0 || width > MaxSide || height > MaxSide)
                        return false;
                    sawFrame = true;
                }
                if (marker == 0xDA)
                {
                    if (!sawFrame || segmentLength < 3)
                        return false;
                    var scanComponents = b[pos + 2];
                    if (scanComponents < 1 || scanComponents > 4 || segmentLength != 6 + 2 * scanComponents)
                        return false;
                }
                pos += segmentLength;
                if (marker == 0xDA)
                {
                    var scanData = false; // a byte of the scan's data, a stuffed 0xFF included (fill bytes are not data)
                    // The scan's data: 0xFF is followed by 0x00 (a stuffed byte), a restart marker or more 0xFF; any other
                    // marker ends the data.
                    while (true)
                    {
                        if (pos >= b.Length - 1)
                            return false;
                        if (b[pos] != 0xFF) { scanData = true; pos++; continue; }
                        var next = b[pos + 1];
                        if (next == 0x00) { scanData = true; pos += 2; continue; }
                        if (next >= 0xD0 && next <= 0xD7) { pos += 2; continue; }
                        if (next == 0xFF) { pos++; continue; }
                        if (!scanData)
                            return false; // a scan with no data
                        if (next == 0xD9)
                            return pos + 2 == b.Length;
                        break; // another segment (a progressive JPEG's next table or scan)
                    }
                }
            }
        }

        // The IHDR fields after the size: a bit depth its colour type allows, compression and filter method 0, and interlace
        // method 0 or 1 (the only values the PNG specification defines).
        private static bool IsPngHeader(byte bitDepth, byte colourType, byte compression, byte filter, byte interlace)
        {
            var depthAllowed = colourType switch
            {
                0 => bitDepth is 1 or 2 or 4 or 8 or 16,
                3 => bitDepth is 1 or 2 or 4 or 8,
                2 or 4 or 6 => bitDepth is 8 or 16,
                _ => false,
            };
            return depthAllowed && compression == 0 && filter == 0 && interlace <= 1;
        }

        private static uint ReadUInt32(ReadOnlySpan<byte> b, int at) =>
            ((uint)b[at] << 24) | ((uint)b[at + 1] << 16) | ((uint)b[at + 2] << 8) | b[at + 3];

        private static bool IsType(ReadOnlySpan<byte> type, string name) =>
            type[0] == name[0] && type[1] == name[1] && type[2] == name[2] && type[3] == name[3];
    }
}
