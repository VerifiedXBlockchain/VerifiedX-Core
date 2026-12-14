using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using ImageMagick;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using VerifiedXCore.Controllers;
using VerifiedXCore.Data;
using VerifiedXCore.EllipticCurve;
using VerifiedXCore.Extensions;
using VerifiedXCore.Models;
using VerifiedXCore.Models.SmartContracts;
using VerifiedXCore.Services;
using VerifiedXCore.SmartContractSourceGenerator;
using VerifiedXCore.Utilities;
using Xunit;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// A token's icon is drawn by the wallet of every holder. From Globals.TokenIconFormatHeight a token icon in any contract
    /// body a transaction carries is empty or a small PNG or JPEG (TokenIconFormat); below it a body is judged as before. Whatever a token deployed
    /// earlier carries, the wallet API hands a wallet only an icon that passes the same check.
    /// </summary>
    [Collection("DbContextSequential")]
    public class TokenIconFormatTests : IDisposable
    {
        private readonly string _tempRoot;
        private readonly string? _priorCustomPath;
        private readonly Block _priorLastBlock;
        private readonly long _priorAudit;
        private readonly long _priorIconHeight;
        private readonly (PrivateKey Key, string Pub, string Address) _owner = NewKey();
        private int _uidCounter;

        public TokenIconFormatTests()
        {
            _tempRoot = Path.Combine(Path.GetTempPath(), $"tokicon_{Guid.NewGuid():N}") + Path.DirectorySeparatorChar;
            Directory.CreateDirectory(_tempRoot);
            _priorCustomPath = Globals.CustomPath;
            Globals.CustomPath = _tempRoot;
            _priorLastBlock = Globals.LastBlock;
            _priorAudit = Globals.PathAuditRulesHeight;
            _priorIconHeight = Globals.TokenIconFormatHeight;
            DbContext.Initialize();
            Globals.LastBlock = new Block { Height = 100 };
            Globals.PathAuditRulesHeight = 50;
            StateData.GetAccountStateTrei().InsertSafe(new AccountStateTrei { Key = _owner.Address, Balance = 100M, Nonce = 0 });
        }

        public void Dispose()
        {
            try { DbContext.CloseDB(); } catch { }
            Globals.LastBlock = _priorLastBlock;
            Globals.PathAuditRulesHeight = _priorAudit;
            Globals.TokenIconFormatHeight = _priorIconHeight;
            Globals.CustomPath = _priorCustomPath;
            try { Directory.Delete(_tempRoot, recursive: true); } catch { }
        }

        private static (PrivateKey, string, string) NewKey()
        {
            var key = new PrivateKey("secp256k1");
            var pub = "04" + Convert.ToHexString(key.publicKey().toString()).ToLowerInvariant();
            return (key, pub, AccountData.GetHumanAddress(pub));
        }

        private static byte[] Image(MagickFormat format, int side = 64, bool lossless = false)
        {
            using var image = new MagickImage(MagickColors.Red, (uint)side, (uint)side);
            if (lossless)
                image.Settings.SetDefine(format, "lossless", true);
            return image.ToByteArray(format);
        }

        // The PNG with a tEXt chunk of the given length put in before its IEND chunk (the last 12 bytes).
        private static byte[] WithTextChunk(byte[] png, int length)
        {
            var chunk = new byte[12 + length];
            chunk[0] = (byte)(length >> 24); chunk[1] = (byte)(length >> 16); chunk[2] = (byte)(length >> 8); chunk[3] = (byte)length;
            "tEXt".Select(c => (byte)c).ToArray().CopyTo(chunk, 4);
            for (var i = 0; i < length; i++) chunk[8 + i] = (byte)'a';
            return png.Take(png.Length - 12).Concat(chunk).Concat(png.Skip(png.Length - 12)).ToArray();
        }

        // The PNG's IHDR chunk (33 bytes with the signature), one empty IDAT chunk, and its IEND chunk.
        private static byte[] WithEmptyImageData(byte[] png) =>
            png.Take(33).Concat(new byte[] { 0, 0, 0, 0, (byte)'I', (byte)'D', (byte)'A', (byte)'T', 0, 0, 0, 0 }).Concat(png.Skip(png.Length - 12)).ToArray();

        // A progressive JPEG: several scans, with tables between them.
        private static byte[] ProgressiveJpeg()
        {
            using var image = new MagickImage(MagickColors.Red, 64, 64);
            image.Settings.Interlace = Interlace.Jpeg;
            return image.ToByteArray(MagickFormat.Jpeg);
        }

        // Where a JPEG's first scan header (FF DA) starts.
        private static int IndexOfScan(byte[] jpeg)
        {
            for (var i = 2; i < jpeg.Length - 1; i++)
                if (jpeg[i] == 0xFF && jpeg[i + 1] == 0xDA)
                    return i;
            throw new InvalidOperationException("no scan");
        }

        private string NextUid() => $"{++_uidCounter:x32}:17902{_uidCounter:00000}";

        private Transaction Deploy(string uid, string? icon, string? iconUrl = null)
        {
            var body = VbtcTestContracts.TokenContractData(uid, _owner.Address, 1000, tokenImageBase: icon, tokenImageUrl: iconUrl);
            var tx = new Transaction
            {
                Timestamp = TimeUtil.GetTime(), FromAddress = _owner.Address, ToAddress = _owner.Address, Amount = 0.0M, Fee = 0, Nonce = 0,
                TransactionType = TransactionType.FTKN_MINT,
                Data = JsonConvert.SerializeObject(new[] { new { Function = "TokenDeploy()", ContractUID = uid, Data = body, MD5List = "NA" } }),
            };
            tx.Fee = FeeCalcService.CalculateTXFee(tx);
            tx.Build();
            tx.Signature = SignatureService.CreateSignature(tx.Hash, _owner.Key, _owner.Pub);
            return tx;
        }

        private Task<(bool, string)> Verify(string? icon, string? iconUrl = null) => TransactionValidatorService.VerifyTX(Deploy(NextUid(), icon, iconUrl));

        private static string B64(byte[] bytes) => Convert.ToBase64String(bytes);

        /// <summary>The PNG and JPEG icons wallets make, Core's default icon and no icon at all deploy under the rule.</summary>
        [Fact]
        public async Task PngJpegDefaultAndEmptyIcons_Deploy_FromTheIconHeight()
        {
            Globals.TokenIconFormatHeight = 101; // the next block's height: the rule is on

            var (pngOk, pngWhy) = await Verify(B64(Image(MagickFormat.Png)));
            Assert.True(pngOk, pngWhy);
            var (prefixedOk, prefixedWhy) = await Verify("data:image/png;base64," + B64(Image(MagickFormat.Png)));
            Assert.True(prefixedOk, prefixedWhy);
            var (jpegOk, jpegWhy) = await Verify(B64(Image(MagickFormat.Jpeg)));
            Assert.True(jpegOk, jpegWhy);
            var (progressiveOk, progressiveWhy) = await Verify(B64(ProgressiveJpeg()));
            Assert.True(progressiveOk, progressiveWhy);
            var (jpegPrefixedOk, jpegPrefixedWhy) = await Verify("data:image/jpeg;base64," + B64(Image(MagickFormat.Jpeg)));
            Assert.True(jpegPrefixedOk, jpegPrefixedWhy);
            var (defaultOk, defaultWhy) = await Verify(null); // the writer puts in TokenSourceGenerator.DefaultImageBase64
            Assert.True(defaultOk, defaultWhy);
            var (emptyOk, emptyWhy) = await Verify(null, iconUrl: "https://example.com/icon.png"); // no icon bytes at all
            Assert.True(emptyOk, emptyWhy);
        }

        /// <summary>Any other image format, bytes that only start like a PNG or JPEG, and an oversized image are refused.</summary>
        [Fact]
        public async Task OtherFormatsAndMalformedOrOversizedIcons_AreRefused_FromTheIconHeight()
        {
            Globals.TokenIconFormatHeight = 101;
            var webp = Image(MagickFormat.WebP, lossless: true);
            var png = Image(MagickFormat.Png);
            var jpeg = Image(MagickFormat.Jpeg);

            async Task Refused(string icon, string expected)
            {
                var (ok, why) = await Verify(icon);
                Assert.False(ok);
                Assert.Contains(expected, why);
            }

            await Refused(B64(webp), "PNG or JPEG");
            await Refused("data:image/webp;base64," + B64(webp), "PNG or JPEG");
            await Refused("data:image/png;base64," + B64(webp), "PNG or JPEG");
            await Refused(B64(Image(MagickFormat.Gif)), "PNG or JPEG");
            // A PNG signature in front of another format's bytes.
            await Refused(B64(png.Take(8).Concat(webp).ToArray()), "PNG or JPEG");
            // A PNG cut short, or with bytes after its end.
            await Refused(B64(png.Take(png.Length - 5).ToArray()), "PNG or JPEG");
            await Refused(B64(png.Concat(webp).ToArray()), "PNG or JPEG");
            // A JPEG start and end around another format's bytes.
            await Refused(B64(new byte[] { 0xFF, 0xD8 }.Concat(webp).Concat(new byte[] { 0xFF, 0xD9 }).ToArray()), "PNG or JPEG");
            // A JPEG with other bytes and a second end marker after it, and a PNG whose image data is empty.
            await Refused(B64(jpeg.Concat(webp).Concat(new byte[] { 0xFF, 0xD9 }).ToArray()), "PNG or JPEG");
            await Refused(B64(WithEmptyImageData(png)), "PNG or JPEG");
            // A PNG whose header names a compression, filter or interlace method, or a bit depth for its colour type, that
            // PNG does not define (IHDR's fields after the size sit at bytes 24 to 28).
            foreach (var (at, value) in new[] { (26, (byte)1), (27, (byte)1), (28, (byte)2), (24, (byte)3), (25, (byte)5) })
            {
                var broken = (byte[])png.Clone();
                broken[at] = value;
                await Refused(B64(broken), "PNG or JPEG");
            }
            // A JPEG whose scan has no header fields, and one whose scan header is followed straight by its end marker.
            var sos = IndexOfScan(jpeg);
            await Refused(B64(jpeg.Take(sos).Concat(new byte[] { 0xFF, 0xDA, 0x00, 0x02, 0xFF, 0xD9 }).ToArray()), "PNG or JPEG");
            var sosLength = (jpeg[sos + 2] << 8) | jpeg[sos + 3];
            await Refused(B64(jpeg.Take(sos + 2 + sosLength).Concat(new byte[] { 0xFF, 0xD9 }).ToArray()), "PNG or JPEG");
            await Refused(B64(jpeg.Take(sos + 2 + sosLength).Concat(new byte[] { 0xFF, 0xFF, 0xFF, 0xD9 }).ToArray()), "PNG or JPEG");
            // A JPEG under a PNG data: prefix.
            await Refused("data:image/png;base64," + B64(jpeg), "type its data: prefix names");
            // A well-formed PNG larger than the cap (a long text chunk, which compresses, so the deploy is within the
            // transaction size cap), and one wider than the largest side.
            await Refused(B64(WithTextChunk(png, TokenIconFormat.MaxBytes)), $"at most {TokenIconFormat.MaxBytes} bytes");
            await Refused(B64(Image(MagickFormat.Png, side: TokenIconFormat.MaxSide + 1)), "PNG or JPEG");
            await Refused("not base64 at all!", "base64");
        }

        /// <summary>Below the icon height a deploy is judged as before: any icon bytes are accepted.</summary>
        [Fact]
        public async Task AnyIcon_StillDeploys_BelowTheIconHeight()
        {
            Globals.TokenIconFormatHeight = 102; // one above the next block

            var (ok, why) = await Verify(B64(Image(MagickFormat.WebP, lossless: true)));
            Assert.True(ok, why);
        }

        /// <summary>A block is judged at its own height: a block below the icon height takes a WebP icon, one at it does not.</summary>
        [Fact]
        public async Task ABlocksOwnHeight_DecidesTheIconRule()
        {
            Globals.TokenIconFormatHeight = 90;
            var webp = B64(Image(MagickFormat.WebP, lossless: true));

            var (belowOk, belowWhy) = await TransactionValidatorService.VerifyTX(Deploy(NextUid(), webp), blockHeight: 89);
            Assert.True(belowOk, belowWhy);
            var (atOk, atWhy) = await TransactionValidatorService.VerifyTX(Deploy(NextUid(), webp), blockHeight: 90);
            Assert.False(atOk);
            Assert.Contains("PNG or JPEG", atWhy);
        }

        private Transaction ContractTx(string function, TransactionType type, string uid, string body)
        {
            var tx = new Transaction
            {
                Timestamp = TimeUtil.GetTime(), FromAddress = _owner.Address, ToAddress = _owner.Address, Amount = 0.0M, Fee = 0, Nonce = 0,
                TransactionType = type,
                Data = JsonConvert.SerializeObject(new[] { new { Function = function, ContractUID = uid, Data = body } }),
            };
            tx.Fee = FeeCalcService.CalculateTXFee(tx);
            tx.Build();
            tx.Signature = SignatureService.CreateSignature(tx.Hash, _owner.Key, _owner.Pub);
            return tx;
        }

        /// <summary>
        /// The rule holds for a token icon in any body a transaction carries, not only a token deploy's: a mint, or a
        /// transfer whose body would replace the contract's, cannot bring one in either.
        /// </summary>
        [Fact]
        public async Task AMintOrTransferBodyWithAnUndrawableTokenIcon_IsRefused_FromTheIconHeight()
        {
            var webp = B64(Image(MagickFormat.WebP, lossless: true));
            var mintUid = NextUid();
            var mint = ContractTx("Mint()", TransactionType.NFT_MINT, mintUid, VbtcTestContracts.TokenContractData(mintUid, _owner.Address, 1000, tokenImageBase: webp));
            var transferUid = NextUid();
            var transfer = ContractTx("Transfer()", TransactionType.NFT_TX, transferUid, VbtcTestContracts.TokenContractData(transferUid, _owner.Address, 1000, tokenImageBase: webp));

            Globals.TokenIconFormatHeight = 102; // below the height the rule is not applied
            var (mintBelowOk, mintBelowWhy) = await TransactionValidatorService.VerifyTX(mint);
            Assert.True(mintBelowOk, mintBelowWhy);

            Globals.TokenIconFormatHeight = 101;
            var (mintOk, mintWhy) = await TransactionValidatorService.VerifyTX(mint);
            Assert.False(mintOk);
            Assert.Contains("PNG or JPEG", mintWhy);
            var (transferOk, transferWhy) = await TransactionValidatorService.VerifyTX(transfer);
            Assert.False(transferOk);
            Assert.Contains("PNG or JPEG", transferWhy);

            var pngUid = NextUid();
            var pngMint = ContractTx("Mint()", TransactionType.NFT_MINT, pngUid, VbtcTestContracts.TokenContractData(pngUid, _owner.Address, 1000, tokenImageBase: B64(Image(MagickFormat.Png))));
            var (pngOk, pngWhy) = await TransactionValidatorService.VerifyTX(pngMint);
            Assert.True(pngOk, pngWhy);
        }

        /// <summary>
        /// The icon rule judges a carried body on the read the contract-body rules already make of it: switching the rule on
        /// reads no body more often, whether or not the body has a token feature.
        /// </summary>
        [Fact]
        public async Task TheIconRule_ReadsNoBodyAgain()
        {
            async Task<int> Reads(Transaction tx)
            {
                var reads = 0;
                SmartContractMain.DecompileForTests = _ => Interlocked.Increment(ref reads);
                try
                {
                    var (ok, why) = await TransactionValidatorService.VerifyTX(tx);
                    Assert.True(ok, why);
                }
                finally { SmartContractMain.DecompileForTests = null; }
                return reads;
            }

            var tokenUid = NextUid();
            var tokenMint = ContractTx("Mint()", TransactionType.NFT_MINT, tokenUid, VbtcTestContracts.TokenContractData(tokenUid, _owner.Address, 1000, tokenImageBase: B64(Image(MagickFormat.Png))));
            var plainUid = NextUid();
            var plainMint = ContractTx("Mint()", TransactionType.NFT_MINT, plainUid, VbtcTestContracts.BuildContractData(plainUid, _owner.Address, null));

            Globals.TokenIconFormatHeight = long.MaxValue;
            var tokenReadsOff = await Reads(tokenMint);
            var plainReadsOff = await Reads(plainMint);
            Globals.TokenIconFormatHeight = 101;
            Assert.Equal(tokenReadsOff, await Reads(tokenMint));
            Assert.Equal(plainReadsOff, await Reads(plainMint));
        }

        private void PutTokenOnChain(string uid, string? icon)
        {
            SmartContractStateTrei.SaveSmartContract(new SmartContractStateTrei
            {
                SmartContractUID = uid,
                ContractData = VbtcTestContracts.TokenContractData(uid, _owner.Address, 1000, tokenImageBase: icon),
                MinterAddress = _owner.Address,
                OwnerAddress = _owner.Address,
                IsToken = true,
                TokenDetails = new TokenDetails { TokenName = "X", TokenTicker = "X", StartingSupply = 1000, CurrentSupply = 1000, ContractOwner = _owner.Address, DecimalPlaces = 2 },
            });
        }

        private static string? IconIn(JToken contract) =>
            contract["Features"]!.First(f => (int)f["FeatureName"]! == (int)FeatureName.Token)["FeatureFeatures"]!["TokenImageBase"]?.ToObject<string?>();

        /// <summary>
        /// A token deployed before the rule keeps its bytes on chain, but GetSmartContractData hands a wallet only an icon
        /// that passes the check; a drawable icon comes through unchanged.
        /// </summary>
        [Fact]
        public async Task GetSmartContractData_BlanksAnUndrawableIcon_AndKeepsADrawableOne()
        {
            var webpUid = NextUid();
            var pngUid = NextUid();
            var png = B64(Image(MagickFormat.Png));
            PutTokenOnChain(webpUid, B64(Image(MagickFormat.WebP, lossless: true)));
            PutTokenOnChain(pngUid, png);

            var webpReply = JObject.Parse(await new SCV1Controller().GetSmartContractData(webpUid));
            Assert.Null(IconIn(webpReply["SmartContractMain"]!));
            Assert.Equal(_owner.Address, (string?)webpReply["CurrentOwner"]);

            var pngReply = JObject.Parse(await new SCV1Controller().GetSmartContractData(pngUid));
            Assert.Equal(png, IconIn(pngReply["SmartContractMain"]!));

            var defaultUid = NextUid();
            PutTokenOnChain(defaultUid, null);
            var defaultReply = JObject.Parse(await new SCV1Controller().GetSmartContractData(defaultUid));
            Assert.Equal(TokenSourceGenerator.DefaultImageBase64, IconIn(defaultReply["SmartContractMain"]!));
        }

        /// <summary>
        /// GetSingleSmartContract answers with the contract and the code written from it: an undrawable icon is in neither,
        /// and a drawable one is in both.
        /// </summary>
        [Fact]
        public async Task GetSingleSmartContract_LeavesAnUndrawableIconOutOfTheContractAndItsCode()
        {
            var webp = B64(Image(MagickFormat.WebP, lossless: true));
            var webpUid = NextUid();
            PutTokenOnChain(webpUid, webp);
            SmartContractMain.SmartContractData.SaveSmartContract(SmartContractMain.GenerateSmartContractInMemory(SmartContractStateTrei.GetSmartContractState(webpUid)!.ContractData), null);

            var reply = await new SCV1Controller().GetSingleSmartContract(webpUid);
            Assert.DoesNotContain(webp, reply);
            var parsed = JArray.Parse(reply);
            Assert.Null(IconIn(parsed[0]["SmartContract"]!));
            Assert.Contains("let TokenImageBase = \"\"", (string)parsed[0]["SmartContractCode"]!);

            var png = B64(Image(MagickFormat.Png));
            var pngUid = NextUid();
            PutTokenOnChain(pngUid, png);
            SmartContractMain.SmartContractData.SaveSmartContract(SmartContractMain.GenerateSmartContractInMemory(SmartContractStateTrei.GetSmartContractState(pngUid)!.ContractData), null);
            var pngParsed = JArray.Parse(await new SCV1Controller().GetSingleSmartContract(pngUid));
            Assert.Equal(png, IconIn(pngParsed[0]["SmartContract"]!));
            Assert.Contains(png, (string)pngParsed[0]["SmartContractCode"]!);
        }

        /// <summary>The wallet's token list (GetAllSmartContracts, tokens only) blanks an undrawable icon the same way.</summary>
        [Fact]
        public async Task GetAllSmartContracts_BlanksAnUndrawableIcon()
        {
            var uid = NextUid();
            PutTokenOnChain(uid, B64(Image(MagickFormat.WebP, lossless: true)));
            AccountData.GetAccounts().InsertSafe(new Account { Address = _owner.Address, PublicKey = _owner.Pub });
            var local = SmartContractMain.GenerateSmartContractInMemory(SmartContractStateTrei.GetSmartContractState(uid)!.ContractData);
            SmartContractMain.SmartContractData.SaveSmartContract(local, null);

            var reply = JObject.Parse(await new SCV1Controller().GetAllSmartContracts(1, excludeToken: false, tokensOnly: true));
            var results = (JArray)reply["Results"]!;
            Assert.Single(results);
            Assert.Null(IconIn(results[0]));
        }
    }
}
