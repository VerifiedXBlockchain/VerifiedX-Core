using VerifiedXCore.Services;
using VerifiedXCore.Utilities;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;

namespace VerifiedXCore.Beacon
{
    public class BeaconClient
    {
        /// <summary>
        /// Percentage of the file being sent and its progress
        /// </summary>
        public static int ProgressValue;

        /// <summary>
        /// Whether an address reaches only this machine or its link: loopback, unspecified, link-local or multicast. An
        /// NFT's beacon is named by whoever sent the NFT, so an asset download never connects to one of these: this
        /// node's own APIs listen there.
        /// </summary>
        internal static bool IsLocalOnly(System.Net.IPAddress address)
        {
            if (address.IsIPv4MappedToIPv6) address = address.MapToIPv4();
            if (System.Net.IPAddress.IsLoopback(address) || address.Equals(System.Net.IPAddress.Any) || address.Equals(System.Net.IPAddress.IPv6Any)
                || address.Equals(System.Net.IPAddress.None) || address.IsIPv6LinkLocal || address.IsIPv6Multicast)
                return true;
            if (address.AddressFamily == AddressFamily.InterNetwork)
            {
                var b = address.GetAddressBytes();
                return b[0] == 0 || b[0] == 127 || (b[0] == 169 && b[1] == 254) || b[0] >= 224;
            }
            return false;
        }

        /// <summary>The longest a connection to a beacon, its TLS handshake included, may take to be set up.</summary>
        internal static readonly TimeSpan BeaconConnectLimit = TimeSpan.FromSeconds(5);

        /// <summary>
        /// A handler for connections to a beacon an NFT names (its asset download and its hub): no redirects, no proxy, and
        /// every connection (each address a name resolves to included) refused when it would reach a local-only address
        /// (<see cref="IsLocalOnly"/>).
        /// </summary>
        internal static SocketsHttpHandler NewBeaconHandler() => new()
        {
            AllowAutoRedirect = false,
            UseProxy = false,
            // A connection, its TLS handshake included, is set up apart from the request that asked for it: without a
            // limit of its own, one the beacon never finishes stays open after the request is given up.
            ConnectTimeout = BeaconConnectLimit,
            ConnectCallback = async (context, cancel) =>
            {
                var host = context.DnsEndPoint.Host;
                var addresses = System.Net.IPAddress.TryParse(host, out var literal)
                    ? new[] { literal }
                    : await System.Net.Dns.GetHostAddressesAsync(host, cancel);
                var targets = addresses.Where(a => !IsLocalOnly(a)).ToList();
                if (targets.Count == 0)
                    throw new HttpRequestException($"A beacon is not reached at a local-only address ({host}).");
                return await ConnectInTurn(targets, context.DnsEndPoint.Port, cancel);
            },
        };

        /// <summary>
        /// A connection to the first of <paramref name="targets"/> that takes one, tried in turn as a connection by name
        /// would be: one the node cannot reach (an IPv6 address on a machine without IPv6) does not stop the rest.
        /// </summary>
        internal static async ValueTask<Stream> ConnectInTurn(IReadOnlyList<System.Net.IPAddress> targets, int port, CancellationToken cancel)
        {
            Exception? last = null;
            foreach (var target in targets)
            {
                cancel.ThrowIfCancellationRequested();
                var socket = new Socket(SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
                try
                {
                    await socket.ConnectAsync(new System.Net.IPEndPoint(target, port), cancel);
                    return new NetworkStream(socket, ownsSocket: true);
                }
                catch (Exception ex) when (!cancel.IsCancellationRequested)
                {
                    socket.Dispose();
                    last = ex;
                }
                catch
                {
                    socket.Dispose();
                    throw;
                }
            }
            throw last ?? new HttpRequestException("No address to connect to.");
        }

        /// <summary>The client asset downloads use (<see cref="NewBeaconHandler"/>). Settable only so tests can stand in a beacon; production code never replaces it.</summary>
        internal static HttpClient AssetDownloadClient = new(NewBeaconHandler());

        /// <summary>
        /// Receive the asset that is tied to the NFT
        /// </summary>
        /// <param name="fileName">Asset you are calling out for</param>
        /// <param name="TargetIP">IP Address of target beacon</param>
        /// <param name="Port">Server listening on this port</param>
        /// <returns>An object (BeaconResponse) with Status and Description</returns>
        public static BeaconResponse Receive(string fileName, string TargetIP, int Port, string scUID)
        {
            try
            {
                bool fileExist = File.Exists(NFTAssetFileUtility.CreateNFTAssetPath(fileName, scUID));
                if (fileExist)
                {
                    //do nothing
                    return new BeaconResponse { Status = -1, Description = "Error: " + "File already exist." };
                }
                else
                {
                    FileStream fs = null;
                    fs = new FileStream(NFTAssetFileUtility.CreateNFTAssetPath(fileName, scUID), FileMode.CreateNew);
                    long current_file_pointer = 0;
                    TcpClient tc = new TcpClient(TargetIP, Port);
                    NetworkStream ns = tc.GetStream();
                    byte[] data_tosend = CreateDataPacket(Encoding.UTF8.GetBytes("224"), Encoding.UTF8.GetBytes(fileName));
                    ns.Write(data_tosend, 0, data_tosend.Length);
                    ns.Flush();
                    bool loop_break = false;
                    while (true)
                    {
                        if (ns.ReadByte() == 2)
                        {
                            byte[] cmd_buffer = new byte[3];
                            ns.Read(cmd_buffer, 0, cmd_buffer.Length);
                            byte[] recv_data = ReadStream(ns);
                            switch (Convert.ToInt32(Encoding.UTF8.GetString(cmd_buffer)))
                            {
                                case 225:
                                    byte[] data_to_send = CreateDataPacket(Encoding.UTF8.GetBytes("226"), Encoding.UTF8.GetBytes(Convert.ToString(current_file_pointer)));
                                    ns.Write(data_to_send, 0, data_to_send.Length);
                                    ns.Flush();
                                    break;

                                case 227:
                                    fs.Seek(current_file_pointer, SeekOrigin.Begin);
                                    fs.Write(recv_data, 0, recv_data.Length);
                                    current_file_pointer = fs.Position;
                                    byte[] data_to_sends = CreateDataPacket(Encoding.UTF8.GetBytes("226"), Encoding.UTF8.GetBytes(Convert.ToString(current_file_pointer)));
                                    ns.Write(data_to_sends, 0, data_to_sends.Length);
                                    ns.Flush();
                                    break;

                                case 228:
                                    {
                                        fs.Close();
                                        loop_break = true;
                                    }
                                    break;
                                default:
                                    break;

                            }
                        }
                        else
                        {
                            loop_break = true;
                            ns.Close();
                            return new BeaconResponse { Status = -1, Description = "Error: " + "File already exist." };
                        }
                        if (loop_break == true)
                        {
                            ns.Close();
                            return new BeaconResponse { Status = 1, Description = "Receive successful." };
                        }
                    }
                }

            }
            catch (Exception e)
            {
                return new BeaconResponse { Status = -1, Description = "Error: " + e.ToString() };
            }
        }

        /// <summary>
        /// Send the asset that is tied to the NFT
        /// </summary>
        /// <param name="FilePath">Asset location that you want to send</param>
        /// <param name="TargetIP">IP Address of target beacon</param>
        /// <param name="Port">Server listening on this port</param>
        /// <returns>An object (BeaconResponse) with Status and Description</returns>
        public static BeaconResponse Send(string FilePath, string TargetIP, int Port)
        {
            try
            {
                BeaconLogUtility.Log("Beginning Beacon Asset Transfer", "BeaconClient.Send()");
                string Selected_file = FilePath;
                string File_name = Path.GetFileName(Selected_file);
                BeaconLogUtility.Log($"Sending File: {File_name}", "BeaconClient.Send()");
                FileStream fs = new FileStream(Selected_file, FileMode.Open);
                TcpClient tc = new TcpClient(TargetIP, Port);
                NetworkStream ns = tc.GetStream();
                byte[] data_tosend = CreateDataPacket(Encoding.UTF8.GetBytes("125"), Encoding.UTF8.GetBytes(File_name));
                ns.Write(data_tosend, 0, data_tosend.Length);
                ns.Flush();
                bool loop_break = false;
                bool loop_break_file_exist = false;
                int progValueRec = 0;
                while (true)
                {
                    if (ns.ReadByte() == 2)
                    {
                        byte[] cmd_buffer = new byte[3];
                        ns.Read(cmd_buffer, 0, cmd_buffer.Length);
                        byte[] recv_data = ReadStream(ns);
                        switch (Convert.ToInt32(Encoding.UTF8.GetString(cmd_buffer)))
                        {
                            case 126:
                                long recv_file_pointer = long.Parse(Encoding.UTF8.GetString(recv_data));
                                if (recv_file_pointer != fs.Length)
                                {
                                    fs.Seek(recv_file_pointer, SeekOrigin.Begin);
                                    int temp_buffer_length = (int)(fs.Length - recv_file_pointer < 20000 ? fs.Length - recv_file_pointer : 20000);
                                    byte[] temp_buffer = new byte[temp_buffer_length];
                                    fs.Read(temp_buffer, 0, temp_buffer.Length);
                                    byte[] data_to_send = CreateDataPacket(Encoding.UTF8.GetBytes("127"), temp_buffer);
                                    ns.Write(data_to_send, 0, data_to_send.Length);
                                    ns.Flush();
                                    ProgressValue = (int)Math.Ceiling((double)recv_file_pointer / (double)fs.Length * 100);
                                    if(ProgressValue > progValueRec)
                                    {
                                        ConsoleWriterService.Output($"{File_name} - Upload Progress: {ProgressValue}%");
                                        BeaconLogUtility.Log($"{File_name} - Upload Progress: {ProgressValue}%", "BeaconClient.Send()");
                                        progValueRec = ProgressValue;
                                    }
                                }
                                else
                                {
                                    byte[] data_to_send = CreateDataPacket(Encoding.UTF8.GetBytes("128"), Encoding.UTF8.GetBytes("Close"));
                                    ns.Write(data_to_send, 0, data_to_send.Length);
                                    ns.Flush();
                                    fs.Close();
                                    loop_break = true;
                                    progValueRec = 0;
                                    BeaconLogUtility.Log($"{File_name} - Upload Closing. Code 128", "BeaconClient.Send()");
                                }
                                break;
                            case 777:
                                BeaconLogUtility.Log($"{File_name} - Already Exist. Code 777.", "BeaconClient.Send()");
                                ns.Flush();
                                fs.Close();
                                progValueRec = 0;
                                loop_break_file_exist = true;
                                break;
                            default:
                                break;
                        }
                    }
                    else
                    {
                        BeaconLogUtility.Log($"{File_name} - NS.ReadBytes != 2. Error.", "BeaconClient.Send()");
                        loop_break = true;
                        ns.Close();
                        return new BeaconResponse { Status = -1, Description = "Error: " + "Error sending asset." };
                    }
                    if (loop_break == true)
                    {
                        progValueRec = 0;
                        ns.Close();
                        return new BeaconResponse { Status = 1, Description = "Send successful." };
                    }
                    if (loop_break_file_exist == true)
                    {
                        progValueRec = 0;
                        ns.Close();
                        return new BeaconResponse { Status = 777, Description = "File Already Exist" };
                    }

                }
            }
            catch (Exception ex)
            {
                BeaconLogUtility.Log($"Unknown Error: {ex.ToString()}", "BeaconClient.Send()");
                return new BeaconResponse { Status = -1, Description = "Error: " + ApiErrorText.For(ex) };
            }
        }

        private static byte[] ReadStream(NetworkStream ns)
        {
            byte[] data_buff = null;

            int b = 0;
            string buff_Length = "";
            while ((b = ns.ReadByte()) != 4)
            {
                buff_Length += (char)b;
            }
            int data_Length = Convert.ToInt32(buff_Length);
            data_buff = new byte[data_Length];
            int byte_Read = 0;
            int byte_Offset = 0;
            while (byte_Offset < data_Length)
            {
                byte_Read = ns.Read(data_buff, byte_Offset, data_Length - byte_Offset);
                byte_Offset += byte_Read;
            }

            return data_buff;
        }

        private static byte[] CreateDataPacket(byte[] cmd, byte[] data)
        {
            byte[] initialize = new byte[1];
            initialize[0] = 2;
            byte[] separator = new byte[1];
            separator[0] = 4;
            byte[] dataLength = Encoding.UTF8.GetBytes(Convert.ToString(data.Length));
            MemoryStream ms = new MemoryStream();
            ms.Write(initialize, 0, initialize.Length);
            ms.Write(cmd, 0, cmd.Length);
            ms.Write(dataLength, 0, dataLength.Length);
            ms.Write(separator, 0, separator.Length);
            ms.Write(data, 0, data.Length);

            return ms.ToArray();
        }

        //////////////////////////////////////////////////////////////////////////////////////////////////////////////////////////////
        //New Method Sending
        //////////////////////////////////////////////////////////////////////////////////////////////////////////////////////////////

        public static async Task<BeaconResponse> Send_New(string FilePath, string TargetIP, int Port, string scUID)
        {
            BeaconLogUtility.Log("Beginning Beacon Asset Transfer", "BeaconClient.Send()");
            string Selected_file = FilePath;
            string File_name = Path.GetFileName(Selected_file);
            BeaconLogUtility.Log($"Sending File: {File_name}", "BeaconClient.Send()");

            string serverIpAddress = TargetIP;
            int serverPort = Port;

            using (var client = Globals.HttpClientFactory.CreateClient())
            {
                // A file upload: it keeps the time it has always had, not the factory's limit for a short request.
                client.Timeout = TimeSpan.FromSeconds(100);
                try
                {
                    // Create a new MultipartFormDataContent
                    using (var formData = new MultipartFormDataContent())
                    {
                        // Read the file as a stream
                        using (var fileStream = File.OpenRead(Selected_file))
                        {
                            // Create a StreamContent from the file stream
                            var fileContent = new StreamContent(fileStream);

                            // Add the file content to the form data
                            formData.Add(fileContent, "file", Path.GetFileName(Selected_file));
                            string url = $"http://{serverIpAddress}:{serverPort}/upload/{scUID}";
                            // Only the answer's status is used: none of its body is read, so what the beacon sends
                            // after its headers takes no memory here.
                            using var request = new HttpRequestMessage(HttpMethod.Post, url) { Content = formData };
                            using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead);

                            // Check if the request was successful (status code 200)
                            if (response.IsSuccessStatusCode)
                            {
                                return new BeaconResponse { Status = 1, Description = "Success" };
                            }
                            else
                            {
                                Console.WriteLine("File upload failed. Status code: " + response.StatusCode);
                                return new BeaconResponse { Status = -1, Description = $"Fail. Reason: {response.StatusCode}" };
                            }
                        }
                    }
                }
                catch (Exception ex)
                {
                    Console.WriteLine("An error occurred: " + ex.Message);
                }
            }

            return new BeaconResponse { Status = -1, Description = "Fail" };
        }

        /// <summary>
        /// The longest asset a node downloads: what a beacon takes for one upload (BeaconStartup). A download is asked for
        /// by whoever sends an NFT, so without a bound the sender decides how much of the receiver's disk it fills. Not a
        /// constant only so that tests can lower it.
        /// </summary>
        internal static long MaxAssetBytes = 152L * 1024 * 1024;

        /// <summary>
        /// The most a node keeps in its NFT asset folder, every contract's assets and thumbnails together, when it downloads
        /// another asset (config NFTAssetStorageMaxMB). Each NFT sent to a node names assets for it to download, so without
        /// a bound on all of them together the senders decide how much of its disk they fill.
        /// </summary>
        internal static long MaxStoredAssetBytes = DefaultStoredAssetMB * 1024 * 1024;
        internal const long DefaultStoredAssetMB = 2048;

        /// <summary>
        /// The free space an asset download leaves on the disk the asset folder is on, whatever room the folder's bound
        /// still gives. Not a constant only so that tests can raise it.
        /// </summary>
        internal static long MinFreeDiskBytes = 1024L * 1024 * 1024;


        /// <summary>
        /// Whether the node has room now to keep an asset of <paramref name="length"/> bytes for the contract, as <see cref="Receive_New"/> takes it.
        /// Asks the node's own disk only, no beacon. True where that cannot be told: the download then finds out.
        /// </summary>
        internal static bool HasRoomFor(string scUID, long length)
        {
            try
            {
                if (!NFTAssetFileUtility.TryResolveAssetPath("x", scUID, false, out var saveArea)) return true;
                var contractFolder = Path.GetDirectoryName(saveArea)!;
                using var storage = new AssetStorage.Reservation(Path.GetDirectoryName(contractFolder)!);
                return storage.TakeEntry(!Directory.Exists(contractFolder)) && storage.Cover(length);
            }
            catch
            {
                return true;
            }
        }

        public static async Task<BeaconResponse> Receive_New(string fileName, string TargetIP, int Port, string scUID)
        {
            // The contract's folder is made only once the storage count has room for it (below).
            if (!NFTAssetFileUtility.TryResolveAssetPath(fileName, scUID, false, out var saveArea))
                throw new ArgumentException($"Unsafe NFT asset path refused. File: '{fileName}', Contract: '{scUID}'");
            bool fileExist = File.Exists(saveArea);
            if (fileExist)
            {
                //do nothing
                return new BeaconResponse { Status = -1, Description = "Error: " + "File already exist." };
            }
            string serverIpAddress = TargetIP;
            int serverPort = Port;
            var scuidFolder = scUID.Replace(":", "");

            var client = AssetDownloadClient;
            {
                try
                {
                    //perform file check
                    var extChkResult = CheckExtension(fileName);
                    if (!extChkResult)
                    {
                        //Extension found in reject list
                        return new BeaconResponse { Status = -1, Description = "Bad Extension Type", Refused = true };
                    }

                    BeaconResponse NoRoom(long length)
                    {
                        const string noRoom = "The node's NFT asset storage is full (NFTAssetStorageMaxMB, or the disk's free space)";
                        SCLogUtility.Log($"{noRoom}: {fileName} of {scUID} was not downloaded.", "BeaconClient.Receive_New()");
                        return new BeaconResponse { Status = -1, Description = noRoom, Refused = true, NoRoom = true, RoomNeeded = length };
                    }
                    // Every byte written, and the file's and its folder's entries, are taken first from the count all
                    // downloads share (AssetStorage); nothing is asked of the beacon when the node keeps no more assets.
                    var contractFolder = Path.GetDirectoryName(saveArea)!;
                    var assetsFolder = Path.GetDirectoryName(contractFolder)!;
                    Directory.CreateDirectory(assetsFolder);
                    using var storage = new AssetStorage.Reservation(assetsFolder);
                    var makesFolder = !Directory.Exists(contractFolder);
                    if (!storage.TakeEntry(makesFolder))
                        return NoRoom(0);

                    string url = $"http://{serverIpAddress}:{serverPort}/download/{scUID}/{fileName}";

                    // The body is read as it arrives, so a file refused at its first bytes is not downloaded any further.
                    // One deadline covers the request and every read of the body, as the client's timeout did for both.
                    using var deadline = client.Timeout > TimeSpan.Zero && client.Timeout != Timeout.InfiniteTimeSpan
                        ? new CancellationTokenSource(client.Timeout) : new CancellationTokenSource();
                    using var response = await client.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, deadline.Token);

                    if (!response.IsSuccessStatusCode)
                    {
                        Console.WriteLine($"File download failed. Status code: {response.StatusCode}");
                        return new BeaconResponse { Status = -1, Description = "Failed" };
                    }

                    // A file announced as longer than a node keeps is refused before any of it is read.
                    const string tooLong = "The asset is longer than this node downloads";
                    if (response.Content.Headers.ContentLength > MaxAssetBytes)
                        return new BeaconResponse { Status = -1, Description = tooLong, Refused = true };
                    if (response.Content.Headers.ContentLength is long announced && !storage.Cover(announced))
                        return NoRoom(announced);

                    // The start of the file says what it is, whatever its name: an image of a kind that is not kept is never written.
                    using var content = await response.Content.ReadAsStreamAsync(deadline.Token);
                    var head = new byte[16];
                    var read = 0;
                    while (read < head.Length)
                    {
                        var n = await content.ReadAsync(head.AsMemory(read), deadline.Token);
                        if (n == 0) break;
                        read += n;
                    }
                    if (ImageKindRefusal(head.AsSpan(0, read)) is { } refusal)
                        return new BeaconResponse { Status = -1, Description = refusal, Refused = true };
                    if (!storage.Cover(read))
                        return NoRoom(read);

                    // Written beside its place under a name of this download's own and moved there whole: a download that
                    // breaks off leaves no file that reads as the asset, and no other asset's file is touched. The name
                    // does not carry the asset's, so an asset whose name is as long as the file system allows still saves.
                    Directory.CreateDirectory(contractFolder);
                    if (makesFolder) storage.FolderMade();
                    var partial = Path.Combine(contractFolder, "." + Guid.NewGuid().ToString("N") + ".part");
                    var created = false;
                    try
                    {
                        using (var fileStream = new FileStream(partial, FileMode.CreateNew))
                        {
                            created = true;
                            await fileStream.WriteAsync(head.AsMemory(0, read), deadline.Token);
                            storage.Wrote(read);
                            // Counted as it is written, whatever length was announced: reading stops at the first byte
                            // past the bound, what was written is deleted below, and the asset is refused.
                            long written = read;
                            var buffer = new byte[81920];
                            int n;
                            while ((n = await content.ReadAsync(buffer, deadline.Token)) > 0)
                            {
                                written += n;
                                if (written > MaxAssetBytes)
                                    return new BeaconResponse { Status = -1, Description = tooLong, Refused = true };
                                if (!storage.Cover(written))
                                    return NoRoom(written);
                                await fileStream.WriteAsync(buffer.AsMemory(0, n), deadline.Token);
                                storage.Wrote(written);
                            }
                        }
                        File.Move(partial, saveArea, overwrite: true);
                        created = false;
                        storage.Keep(new FileInfo(saveArea).Length);
                    }
                    finally
                    {
                        if (created)
                        {
                            storage.Wrote(0);
                            File.Delete(partial);
                        }
                    }

                    Console.WriteLine("File downloaded successfully!");
                    return new BeaconResponse { Status = 1, Description = "Success" };
                }
                catch (Exception ex)
                {
                    Console.WriteLine($"An error occurred while downloading the file: {ex.Message}");
                }
                return new BeaconResponse { Status = -1, Description = "Fail" };
            }

        }

        private static readonly byte[] Riff = { (byte)'R', (byte)'I', (byte)'F', (byte)'F' };
        private static readonly byte[] WebP = { (byte)'W', (byte)'E', (byte)'B', (byte)'P' };
        private static readonly byte[] Vp8Lossy = { (byte)'V', (byte)'P', (byte)'8', (byte)' ' };

        /// <summary>
        /// Why a downloaded file is not kept, from its first bytes, or null. A WebP image is kept only in its plain lossy
        /// form (a RIFF/WEBP file whose first chunk is "VP8 "): the lossless, alpha, animated and extended forms are
        /// decoded by code that wallets displaying the asset may ship in a version that mishandles a crafted file, and
        /// the node downloads assets without being asked. Files that are not WebP are not judged here.
        /// </summary>
        internal static string? ImageKindRefusal(ReadOnlySpan<byte> head)
        {
            var isWebP = head.Length >= 12 && head.Slice(0, 4).SequenceEqual(Riff) && head.Slice(8, 4).SequenceEqual(WebP);
            if (!isWebP) return null;
            var plainLossy = head.Length >= 16 && head.Slice(12, 4).SequenceEqual(Vp8Lossy);
            return plainLossy ? null : "WebP image of a kind that is not downloaded (lossless, alpha, animated or extended)";
        }

        /// <summary>The recipient's check is the beacon's own (<see cref="BeaconPaths.ExtensionAllowed"/>): the reject list, whatever the case of the extension.</summary>
        private static bool CheckExtension(string fileName) => BeaconPaths.ExtensionAllowed(fileName);
    }
}
