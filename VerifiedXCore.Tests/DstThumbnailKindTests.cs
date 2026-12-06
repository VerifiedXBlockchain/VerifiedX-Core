using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json;
using VerifiedXCore.DST;
using VerifiedXCore.Models.DST;
using VerifiedXCore.Utilities;
using Xunit;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// A node fetches a shop's thumbnails when its user browses the shop, and the wallet shows them. What a shop sends as
    /// a thumbnail is judged by its first bytes, as an NFT's assets are: a WebP image is kept only in its plain lossy
    /// form, under whatever name it is sent, and one of another form is asked for no further and not written. Every
    /// other thumbnail is saved as it arrives. Driven through both clients' GetListingAssetThumbnails against a shop
    /// answering over UDP.
    /// </summary>
    [Collection("DbContextSequential")]
    public class DstThumbnailKindTests : IDisposable
    {
        private readonly string _contract = Guid.NewGuid().ToString("N") + ":1790000000";

        public void Dispose()
        {
            if (NFTAssetFileUtility.TryResolveAssetPath("x", _contract, false, out var path))
                try { Directory.Delete(Path.GetDirectoryName(path)!, recursive: true); } catch { }
        }

        /// <summary>A RIFF/WEBP file whose first chunk is <paramref name="chunk"/>, followed by some payload.</summary>
        private static byte[] WebP(string chunk, int payload = 64)
        {
            var body = Encoding.ASCII.GetBytes("WEBP" + chunk).Concat(BitConverter.GetBytes(payload)).Concat(Enumerable.Repeat((byte)0x2f, payload)).ToArray();
            return Encoding.ASCII.GetBytes("RIFF").Concat(BitConverter.GetBytes(body.Length)).Concat(body).ToArray();
        }

        private static byte[] Jpeg(int length) => new byte[] { 0xFF, 0xD8, 0xFF, 0xE0 }.Concat(Enumerable.Repeat((byte)0x11, length - 4)).ToArray();

        /// <summary>
        /// A shop that lists one asset and sends its thumbnail in packets of a sequence number and up to 1,024 bytes, as
        /// the shop's own code does. Counts the packets it was asked for.
        /// </summary>
        private sealed class Shop : IDisposable
        {
            private readonly UdpClient _udp = new(new IPEndPoint(IPAddress.Loopback, 0));
            private readonly CancellationTokenSource _stop = new();
            public IPEndPoint EndPoint => (IPEndPoint)_udp.Client.LocalEndPoint!;
            public int PacketsAskedFor;

            public Shop(string contract, string asset, byte[] thumbnail)
            {
                _ = Task.Run(async () =>
                {
                    while (!_stop.IsCancellationRequested)
                    {
                        UdpReceiveResult got;
                        try { got = await _udp.ReceiveAsync(_stop.Token); } catch { return; }
                        var message = JsonConvert.DeserializeObject<Message>(Encoding.UTF8.GetString(got.Buffer));
                        if (message == null) continue;
                        var parts = (message.Data ?? "").Split(',');
                        if (parts.Length == 4 && int.TryParse(parts[3], out var sequence))
                        {
                            // A request for one packet of the thumbnail: "{id},{asset},{contract},{sequence}".
                            Interlocked.Increment(ref PacketsAskedFor);
                            var data = thumbnail.Skip(sequence * 1024).Take(1024).ToArray();
                            await _udp.SendAsync(BitConverter.GetBytes(sequence).Concat(data).ToArray(), got.RemoteEndPoint);
                        }
                        else
                        {
                            // The request for the listing's assets.
                            var list = new Message { Data = $"{contract}<|>{JsonConvert.SerializeObject(new[] { asset })}" };
                            await _udp.SendAsync(Encoding.UTF8.GetBytes(JsonConvert.SerializeObject(list)), got.RemoteEndPoint);
                        }
                    }
                });
            }

            public void Dispose() { _stop.Cancel(); _udp.Dispose(); }
        }

        /// <summary>Points a client at the shop: the socket it asks from and the shop's address are the client's own statics.</summary>
        private static UdpClient Connect(Type client, Shop shop)
        {
            const BindingFlags statics = BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public;
            var socket = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
            client.GetField("udpAssets", statics)!.SetValue(null, socket);
            client.GetField("ConnectedShopServerAssets", statics)!.SetValue(null, shop.EndPoint);
            return socket;
        }

        private async Task<(string Path, int Packets)> Browse(Type client, string asset, byte[] thumbnail)
        {
            using var shop = new Shop(_contract, asset, thumbnail);
            using var socket = Connect(client, shop);
            var request = new Message { Type = MessageType.AssetReq, ComType = MessageComType.Request, Data = _contract };
            var fetch = client == typeof(DSTClient) ? DSTClient.GetListingAssetThumbnails(request, _contract) : DSTMultiClient.GetListingAssetThumbnails(request, _contract);
            await fetch.WaitAsync(TimeSpan.FromSeconds(60));
            var name = NFTAssetFileUtility.ThumbnailRequestName(asset)!;
            return (NFTAssetFileUtility.CreateNFTAssetPath(name, _contract, true), shop.PacketsAskedFor);
        }

        public static IEnumerable<object[]> Clients() => new[] { new object[] { typeof(DSTClient) }, new object[] { typeof(DSTMultiClient) } };

        [Theory]
        [MemberData(nameof(Clients))]
        public async Task AShopsThumbnailThatIsAWebPNotPlainLossy_IsNotWritten_AndIsAskedForNoFurther(Type client)
        {
            // Five packets long, and named as every thumbnail is: .jpg.
            var (path, packets) = await Browse(client, "art.png", WebP("VP8L", payload: 5_000));

            Assert.EndsWith(".jpg", path);
            Assert.False(File.Exists(path));
            Assert.Equal(1, packets); // its first packet said what it was
        }

        [Theory]
        [MemberData(nameof(Clients))]
        public async Task AShopsThumbnailOfAKindThatIsKept_IsSavedWhole(Type client)
        {
            var jpeg = Jpeg(2_500);
            var (path, packets) = await Browse(client, "art.png", jpeg);
            Assert.Equal(3, packets);
            Assert.Equal(jpeg, File.ReadAllBytes(path));
        }

        [Theory]
        [MemberData(nameof(Clients))]
        public async Task AShopsThumbnailThatIsAPlainLossyWebP_IsSaved(Type client)
        {
            var webp = WebP("VP8 ", payload: 300);
            var (path, _) = await Browse(client, "art.png", webp);
            Assert.Equal(webp, File.ReadAllBytes(path));
        }

        [Theory]
        [InlineData("VP8L")]
        [InlineData("VP8X")]
        [InlineData("ALPH")]
        [InlineData("ANIM")]
        public void TheCheck_IsTheOneAnNftsAssetsGet(string firstChunk)
        {
            var file = WebP(firstChunk);
            Assert.Equal(VerifiedXCore.Beacon.BeaconClient.ImageKindRefusal(file.AsSpan(0, 16)), DSTClient.ThumbnailKindRefusal(file));
            Assert.NotNull(DSTClient.ThumbnailKindRefusal(file));
            Assert.NotNull(DSTClient.ThumbnailKindRefusal(file.Take(14).ToArray())); // a WebP too short to say which form it is
            Assert.Null(DSTClient.ThumbnailKindRefusal(WebP("VP8 ")));
            Assert.Null(DSTClient.ThumbnailKindRefusal(Jpeg(64)));
            Assert.Null(DSTClient.ThumbnailKindRefusal(Array.Empty<byte>()));
            Assert.Null(DSTClient.ThumbnailKindRefusal(null));
        }
    }
}
