using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc.ModelBinding.Validation;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using VerifiedXCore.Extensions;
using VerifiedXCore.Models;
using VerifiedXCore.Models.DST;
using VerifiedXCore.Models.SmartContracts;
using VerifiedXCore.P2P;
using VerifiedXCore.Services;
using VerifiedXCore.Utilities;
using System;
using System.Net;
using System.Net.Mail;
using System.Net.Sockets;
using System.Reflection.Metadata;
using System.Security.Cryptography;
using System.Text;

namespace VerifiedXCore.DST
{
    public class MessageService
    {
        public static async Task ProcessMessage(string payload, IPEndPoint endPoint, UdpClient udpClient, string shopURL = "NA")
        {
            // What a message asks of this node's stores is a request's of its sender, as with what comes by HTTP or a hub (StoreRoom).
            using var request = VerifiedXCore.Data.StoreRoom.ForARequest(RemoteIp.Group(endPoint?.Address) ?? "");
            try
            {
                if (string.IsNullOrEmpty(payload) || payload == "ack" || payload == "nack" || payload == "fail" || payload == "dc" || payload == "echo")
                {
                    if (Globals.ShowSTUNMessagesInConsole)
                        Console.WriteLine(payload);
                }
                else
                {

                    if (!string.IsNullOrEmpty(payload))
                    {
                        if (Globals.ShowSTUNMessagesInConsole)
                            Console.WriteLine(payload + "\n");

                        var message = JsonConvert.DeserializeObject<Message>(payload);

                        if (shopURL == "NA")
                        {
                            if (Globals.ConnectedClients.TryGetValue(endPoint.ToString(), out var client))
                            {
                                client.LastReceiveMessage = TimeUtil.GetTime();
                                if (message != null)
                                {
                                    if (message.Type != MessageType.KeepAlive && message.Type != MessageType.ShopKeepAlive && message.Type != MessageType.STUNKeepAlive)
                                        client.LastMessageSent = message;
                                }


                                Globals.ConnectedClients[endPoint.ToString()] = client;
                            }
                        }
                        else
                        {
                            if (DSTMultiClient.ShopConnections.TryGetValue(shopURL, out ShopConnection? shopConnection))
                            {
                                shopConnection.LastReceiveMessage = TimeUtil.GetTime();
                                if (message != null)
                                {
                                    if (message.Type != MessageType.KeepAlive && message.Type != MessageType.ShopKeepAlive && message.Type != MessageType.STUNKeepAlive)
                                        shopConnection.LastMessageSent = message;
                                }
                                DSTMultiClient.ShopConnections[shopConnection.ShopURL] = shopConnection;
                            }
                        }

                        //var ipTest = endPoint.ToString();
                        //if (ipTest.StartsWith("142"))
                        //{
                        //    Console.WriteLine($"Message from shop: {ipTest} - Received at {TimeUtil.GetTime()} - Message Type : {message.Type}");
                        //    if (message.Type == MessageType.DecShop)
                        //    {
                        //        Console.WriteLine(message.Data);
                        //    }
                        //}

                        if (message != null)
                        {
                            switch (message.Type)
                            {
                                case MessageType.STUN:
                                    STUNClientConnect(message, endPoint, udpClient);
                                    break;
                                case MessageType.PunchClient:
                                    PunchClient(message, endPoint, udpClient);
                                    break;
                                case MessageType.AssetPunchClient:
                                    AssetPunchClient(message, endPoint, udpClient);
                                    break;
                                case MessageType.KeepAlive:
                                    if (shopURL == "NA")
                                        KeepAlive(message, endPoint, udpClient);
                                    else
                                        KeepAlive(message, endPoint, udpClient, shopURL);
                                    break;
                                case MessageType.STUNKeepAlive:
                                    STUNKeepAlive(message, endPoint, udpClient);
                                    break;
                                case MessageType.ShopConnect:
                                    ShopConnect(message, endPoint, udpClient);
                                    break;
                                case MessageType.ShopKeepAlive:
                                    ShopKeepAlive(message, endPoint, udpClient);
                                    break;
                                case MessageType.STUNConnect:
                                    STUNConnect(message, endPoint, udpClient);
                                    break;
                                case MessageType.DecShop:
                                    if (shopURL == "NA")
                                        DecShopMessage(message, endPoint, udpClient);
                                    else
                                        DecShopMessage(message, endPoint, udpClient, shopURL);
                                    break;
                                case MessageType.Chat:
                                    ChatMessage(message, endPoint, udpClient);
                                    break;
                                case MessageType.ChatRec:
                                    ChatMessageReceived(message);
                                    break;
                                case MessageType.AssetReq:
                                    await Task.Run(() => AssetRequest(message, endPoint, udpClient)); // to its end: what it looks up is the request's still
                                    break;
                                case MessageType.Bid:
                                    ProcessBid(message, endPoint, udpClient);
                                    break;
                                case MessageType.Purchase:
                                    ProcessBuyNow(message, endPoint, udpClient);
                                    break;
                                case MessageType.Ping:
                                    _ = Ping(message, endPoint, udpClient);
                                    break;
                                case MessageType.STUNSecret:
                                    ReceiveStunSecret(message, endPoint, udpClient);
                                    break;
                                case MessageType.STUNSecretConfirm:
                                    ConfirmStunSecret(message, endPoint, udpClient);
                                    break;
                                default:
                                    break;
                            }
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                if (Globals.ShowSTUNMessagesInConsole)
                    Console.WriteLine($"Message Error: {ex.ToString()}");
            }
        }
        public static async Task STUNClientConnect(Message message, IPEndPoint endPoint, UdpClient udpClient)
        {
            if (!string.IsNullOrEmpty(message.Data))
            {
                //tell SHOP TO RESPOND if connected to this server.
                //respond with some kind of fail or success
                var ipEndPoint = message.Data.Split(':');
                var ip = ipEndPoint[0];
                var port = ipEndPoint[1];

                if (Globals.ConnectedShops.TryGetValue(message.Data, out var shop))
                {
                    // Only a shop that returned the secret issued to its endpoint registered from there; the punch is
                    // signed with it, so the shop can tell it from a datagram that merely claims this server's address.
                    if (shop.IsConnected && shop.StunSecretConfirmed && !string.IsNullOrEmpty(shop.StunSecret))
                    {
                        //create ack packet to send
                        var successMessage = Encoding.UTF8.GetBytes("ack");

                        var dataString = $"{endPoint.Address}:{endPoint.Port}";

                        //create message for to send to shop to initiate the punch
                        var remoteMessage = DstSessionAuth.SignedPunch(shop.StunSecret, dataString);
                        var remoteDataPayload = JsonConvert.SerializeObject(remoteMessage);
                        var remoteClientPunchmessage = Encoding.UTF8.GetBytes(remoteDataPayload);

                        //parse the clients sent shop IP:Port into an IPEndpoint to send UDP packet
                        var remoteEndPoint = IPEndPoint.Parse(message.Data);

                        //send to shop to inform them to initiate the punch
                        udpClient.Send(remoteClientPunchmessage, remoteEndPoint);

                        //let origin endpoint know they can finish the udp punch through
                        udpClient.Send(successMessage, endPoint);
                    }
                }
                else
                {
                    //shop not connected to this STUN server. find another.
                    var notFoundMessage = Encoding.UTF8.GetBytes("nack");
                    udpClient.Send(notFoundMessage, endPoint);
                }

                //var failMessage = Encoding.UTF8.GetBytes("fail");
                //udpClient.Send(failMessage, endPoint);
            }
        }

        // The punch handlers send to an endpoint the datagram names. Answered for anyone, they let a spoofed datagram
        // aim this node's packets at any address (PunchClient) or any port of the sender's address (AssetPunchClient).

        /// <summary>Whether a datagram came from the STUN server this node registered with (or a configured one).</summary>
        internal static bool IsFromStunServer(IPEndPoint endPoint)
        {
            var from = endPoint.ToString();
            return (Globals.STUNServer?.IPAddress == from) || Globals.STUNServers.Any(s => s?.ServerIPPort == from);
        }

        public static void PunchClient(Message message, IPEndPoint endPoint, UdpClient udpClient)
        {
            if (!IsFromStunServer(endPoint) || !DstSessionAuth.PunchIsAuthentic(message, endPoint.ToString(), TimeUtil.GetTime())
                || !IPEndPoint.TryParse(message.Data ?? "", out var remoteEndPoint) || remoteEndPoint.Port == 0)
                return;
            udpClient.Send(Encoding.UTF8.GetBytes("ack"), remoteEndPoint);
        }
        public static void AssetPunchClient(Message message, IPEndPoint endPoint, UdpClient udpClient)
        {
            if (!Globals.ConnectedClients.ContainsKey(endPoint.ToString())
                || !int.TryParse(message.Data, out var port) || port < IPEndPoint.MinPort + 1 || port > IPEndPoint.MaxPort)
                return;
            udpClient.Send(Encoding.UTF8.GetBytes("echo"), new IPEndPoint(endPoint.Address, port));
        }
        /// <summary>NEW-21: bound on the DST connection tables (entries were never pruned).</summary>
        public const int MaxDstConnections = 1000;

        /// <summary>NEW-21: whether a NEW entry may be added (existing endpoints always refresh).</summary>
        public static bool CanTrack(System.Collections.Concurrent.ConcurrentDictionary<string, DSTConnection> table, string key) =>
            table.ContainsKey(key) || table.Count < MaxDstConnections;

        /// <summary>NEW-21: the first message is kept for the session; an oversized one is not stored.</summary>
        private static Message? Bounded(Message message) => (message?.Data?.Length ?? 0) <= 4096 ? message : null;

        public static void STUNConnect(Message message, IPEndPoint endPoint, UdpClient udpClient)
        {
            if (message.Data == "helo" && CanTrack(Globals.ConnectedShops, endPoint.ToString()))
            {
                // Keyed by the endpoint the helo came from, never by the address it names: the entry holds the secret
                // issued to that endpoint.
                Globals.ConnectedShops.TryGetValue(endPoint.ToString(), out var shop);
                if (shop != null)
                {
                    shop.LastReceiveMessage = TimeUtil.GetTime();
                }
                else
                {
                    shop = new DSTConnection
                    {
                        LastReceiveMessage = TimeUtil.GetTime(),
                        ConnectDate = TimeUtil.GetTime(),
                        IPAddress = endPoint.ToString(),
                        InitialMessage = Bounded(message),
                        ConnectionId = RandomStringUtility.GetRandomString(12, true),
                        StunSecret = DstSessionAuth.NewSecret()
                    };
                }

                Globals.ConnectedShops[endPoint.ToString()] = shop;
                var successMessage = Encoding.UTF8.GetBytes("echo");
                udpClient.Send(successMessage, endPoint);
                // The secret goes in its own datagram after "echo", which a registering shop waits for byte for byte.
                var secret = new Message { Type = MessageType.STUNSecret, Data = shop.StunSecret, ResponseMessage = true };
                secret.Build();
                udpClient.Send(Encoding.UTF8.GetBytes(JsonConvert.SerializeObject(secret)), endPoint);
            }
        }
        public static void ShopConnect(Message message, IPEndPoint endPoint, UdpClient udpClient)
        {
            if(message.Data == "helo" && CanTrack(Globals.ConnectedClients, endPoint.ToString()))
            {
                // A helo is accepted only with the cookie this shop sent to its source endpoint, so the source can receive
                // there; without one it gets the cookie and nothing is recorded.
                if (!DstSessionAuth.CookieIsValid(message.Auth, endPoint.ToString(), TimeUtil.GetTime()))
                {
                    var cookie = new Message { Type = MessageType.ShopCookie, Data = DstSessionAuth.Cookie(endPoint.ToString(), TimeUtil.GetTime()), ResponseMessage = true };
                    cookie.Build();
                    udpClient.Send(Encoding.UTF8.GetBytes(JsonConvert.SerializeObject(cookie)), endPoint);
                    return;
                }

                Globals.ConnectedClients.TryGetValue(message.IPAddress, out var client);
                if(client != null)
                {
                    client.LastReceiveMessage = TimeUtil.GetTime();
                    Globals.ConnectedClients[endPoint.ToString()] = client;
                }
                else
                {
                    client = new DSTConnection
                    {
                        LastReceiveMessage = TimeUtil.GetTime(),
                        ConnectDate = TimeUtil.GetTime(),
                        IPAddress = endPoint.ToString(),
                        InitialMessage = Bounded(message),
                        ConnectionId = RandomStringUtility.GetRandomString(12, true)
                    };
                }

                Globals.ConnectedClients[endPoint.ToString()] = client;
                var successMessage = Encoding.UTF8.GetBytes("echo");
                TcpClient tcpClient = new TcpClient();
                udpClient.Send(successMessage, endPoint);
            }
        }

        /// <summary>Shop side: the secret the STUN server it registered with issued; kept and returned to confirm the registration.</summary>
        public static void ReceiveStunSecret(Message message, IPEndPoint endPoint, UdpClient udpClient)
        {
            if (!IsFromStunServer(endPoint) || string.IsNullOrEmpty(message.Data) || message.Data.Length > 64)
                return;
            DstSessionAuth.StunSecrets[endPoint.ToString()] = message.Data;
            var confirm = new Message { Type = MessageType.STUNSecretConfirm, Data = message.Data, ResponseMessage = true };
            confirm.Build();
            udpClient.Send(Encoding.UTF8.GetBytes(JsonConvert.SerializeObject(confirm)), endPoint);
        }

        /// <summary>
        /// STUN side: a shop returning the secret issued to its endpoint. From then on punches are forwarded to it and it is
        /// kept alive, which starts here if its keep-alive request came before the confirmation.
        /// </summary>
        public static void ConfirmStunSecret(Message message, IPEndPoint endPoint, UdpClient udpClient)
        {
            if (Globals.ConnectedShops.TryGetValue(endPoint.ToString(), out var shop) && !string.IsNullOrEmpty(shop.StunSecret)
                && !string.IsNullOrEmpty(message.Data) && message.Data.Length == shop.StunSecret.Length
                && CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(message.Data), Encoding.UTF8.GetBytes(shop.StunSecret)))
            {
                shop.StunSecretConfirmed = true;
                StartShopKeepAlive(shop, endPoint, udpClient);
            }
        }

        /// <summary>STUN side: keeps a confirmed shop alive and lists it among the connected endpoints.</summary>
        private static void StartShopKeepAlive(DSTConnection shop, IPEndPoint endPoint, UdpClient udpClient)
        {
            shop.LastReceiveMessage = TimeUtil.GetTime();
            if (!shop.KeepAliveStarted)
            {
                shop.KeepAliveStarted = true;
                _ = KeepAliveService.KeepAlive(7, endPoint, udpClient, shop.ConnectionId, true);
            }
            Globals.ConnectedClients[endPoint.ToString()] = shop;
        }

        public static void KeepAlive(Message message, IPEndPoint endPoint, UdpClient udpClient, string shopURL = "NA")
        {
            if (message.Type == MessageType.KeepAlive)
            {
                message.ReceivedTimestamp = TimeUtil.GetTime();

                if(shopURL == "NA")
                {
                    if (Globals.ConnectedClients.TryGetValue(endPoint.ToString(), out var client))
                    {
                        if (client != null)
                        {
                            client.LastReceiveMessage = TimeUtil.GetTime();
                            if (!client.KeepAliveStarted)
                            {
                                client.KeepAliveStarted = true;
                                _ = KeepAliveService.KeepAlive(7, endPoint, udpClient, client.ConnectionId);
                            }


                            Globals.ConnectedClients[endPoint.ToString()] = client;
                        }
                    }
                    else
                    {
                        // NEW-21: an unsolicited KeepAlive from an unknown endpoint used to create a permanent client
                        // entry and start a keepalive loop toward that (spoofable) source - ~100x UDP reflection. A client
                        // is added only by its "helo" (ShopConnect); anything else is ignored.
                    }
                }
                else
                {
                    if(DSTMultiClient.ShopConnections.TryGetValue(shopURL, out ShopConnection? shopConnection))
                    {
                        shopConnection.LastReceiveMessage = TimeUtil.GetTime();
                        if(!shopConnection.KeepAliveStarted)
                        {
                            shopConnection.KeepAliveStarted = true;
                            _ = KeepAliveService.KeepAlive(7, endPoint, udpClient, shopConnection.ConnectionId, false, false, shopURL);
                        }

                        DSTMultiClient.ShopConnections[shopConnection.ShopURL] = shopConnection;
                    }
                    else
                    {

                    }
                }
            }
        }
        public static void ShopKeepAlive(Message message, IPEndPoint endPoint, UdpClient udpClient)
        {
            if (message.Type == MessageType.ShopKeepAlive)
            {
                message.ReceivedTimestamp = TimeUtil.GetTime();

                // Only a shop that returned its registration secret showed it receives at this endpoint: an unconfirmed
                // entry (a helo from a spoofed source) gets no keep-alive loop and is not listed as a client, which
                // AssetPunchClient would echo to.
                if (Globals.ConnectedShops.TryGetValue(endPoint.ToString(), out var shop) && shop != null && shop.StunSecretConfirmed)
                    StartShopKeepAlive(shop, endPoint, udpClient);
            }
        }

        public static void STUNKeepAlive(Message message, IPEndPoint endPoint, UdpClient udpClient)
        {
            if (message.Type == MessageType.STUNKeepAlive)
            {
                message.ReceivedTimestamp = TimeUtil.GetTime();

                if (Globals.STUNServer != null)
                {
                    Globals.STUNServer.LastReceiveMessage = TimeUtil.GetTime();
                    if (!Globals.STUNServer.KeepAliveStarted)
                    {
                        Globals.STUNServer.KeepAliveStarted = true;
                        _ = KeepAliveService.KeepAlive(7, endPoint, udpClient, Globals.STUNServer.ConnectionId, false, true);
                    }
                }
            }
        }

        public static void DecShopMessage(Message message, IPEndPoint endPoint, UdpClient udpClient, string shopURL = "NA")
        {
            // A request is answered only to a sender that completed the shop handshake, as AssetReq and Bid are. The reply
            // goes to the datagram's source address, which a UDP sender can forge, so answering anyone made the shop send
            // multi-KB listings to addresses that never asked.
            if (message.ComType == MessageComType.Request && !Globals.ConnectedClients.ContainsKey(endPoint.ToString()))
                return;

            var respMessage = DecShopMessageService.ProcessMessage(message, shopURL);

            if(respMessage != null)
            {
                var messagePayload = GenerateMessage(respMessage, false);

                var successMessage = Encoding.UTF8.GetBytes(messagePayload);
                udpClient.Send(successMessage, endPoint);
            }
        }

        public static void ChatMessage(Message message, IPEndPoint endPoint, UdpClient udpClient)
        {
            if(message.Type == MessageType.Chat)
            {
                message.ReceivedTimestamp = TimeUtil.GetTime();

                var chatMessage = JsonConvert.DeserializeObject<Chat.ChatMessage>(message.Data);
                if(chatMessage != null)
                {
                    var messageLengthCheck = chatMessage.Message.ToLengthCheck(240);
                    if (chatMessage.IsMessageTrusted && messageLengthCheck)
                    {
                        chatMessage.MessageReceived = true;
                        if (!chatMessage.IsShopSentMessage)
                        {
                            //Adds user to shop message list
                            if (Globals.ShopChatUsers.TryGetValue(chatMessage.FromAddress, out var chatUser))
                            {
                                Globals.ShopChatUsers[chatMessage.FromAddress] = chatUser;
                            }
                            else
                            {
                                Globals.ShopChatUsers.TryAdd(chatMessage.FromAddress, endPoint);
                            }

                            //Adds chat message to global chat list.
                            if (Globals.ChatMessageDict.TryGetValue(chatMessage.FromAddress, out var chatMessageList))
                            {
                                chatMessageList.Add(chatMessage);
                                Globals.ChatMessageDict[chatMessage.FromAddress] = chatMessageList;
                            }
                            else
                            {
                                List<Chat.ChatMessage> chatMessages = new List<Chat.ChatMessage>{ chatMessage };
                                Globals.ChatMessageDict[chatMessage.FromAddress] = chatMessages;
                            }

                            var messageBytes = Chat.CreateChatReceivedMessage(chatMessage);
                            if (messageBytes != null)
                                udpClient.Send(messageBytes, endPoint);
                        }
                        else
                        {
                            if (Globals.ChatMessageDict.TryGetValue(chatMessage.ShopURL, out var chatMessageList))
                            {
                                if (Chat.ValidateChatMessage(chatMessage))
                                {
                                    chatMessageList.Add(chatMessage);
                                    Globals.ChatMessageDict[chatMessage.ShopURL] = chatMessageList;
                                }
                            }
                            else
                            {
                                List<Chat.ChatMessage> chatMessages = new List<Chat.ChatMessage> { chatMessage };
                                Globals.ChatMessageDict[chatMessage.FromAddress] = chatMessages;
                            }

                            var messageBytes = Chat.CreateChatReceivedMessage(chatMessage);
                            if (messageBytes != null)
                                udpClient.Send(messageBytes, endPoint);
                        }
                    }
                }

            }
        }
        public static void ChatMessageReceived(Message message)
        {
            if (message.Type == MessageType.ChatRec)
            {
                message.ReceivedTimestamp = TimeUtil.GetTime();
                var dataSplit = message.Data.Split(',');
                var key = dataSplit[0];
                var messageId = dataSplit[1];
                if(Globals.ChatMessageDict.TryGetValue(key, out var chatMessageList))
                {
                    var chatMessage = chatMessageList.Where(x => x.Id == messageId).FirstOrDefault();
                    if(chatMessage != null)
                    {
                        chatMessage.MessageReceived = true;
                        Globals.ChatMessageDict[key] = chatMessageList;
                    }
                    
                }
            }
        }

        /// <summary>VX-04: true when <paramref name="scUID"/> is a contract this shop lists.</summary>
        internal static bool IsListedOnThisShop(string? scUID)
        {
            if (string.IsNullOrEmpty(scUID)) return false;
            var listings = Listing.GetAllListings();
            return listings != null && listings.Any(l => l.SmartContractUID == scUID);
        }

        /// <summary>
        /// VX-04: true when <paramref name="requestedName"/> is the thumbnail name of one of the assets of
        /// listed contract <paramref name="scUID"/> (same mapping the buyer uses to request it).
        /// </summary>
        internal static async Task<bool> IsListedAssetThumbnail(string? scUID, string? requestedName)
        {
            if (string.IsNullOrEmpty(requestedName) || !IsListedOnThisShop(scUID)) return false;
            var sc = SmartContractMain.SmartContractData.GetSmartContract(scUID);
            if (sc == null) return false;
            var assets = await NFTAssetFileUtility.GetAssetListFromSmartContract(sc);
            return assets.Any(a => string.Equals(NFTAssetFileUtility.ThumbnailRequestName(a), requestedName, StringComparison.Ordinal));
        }

        public static async Task AssetRequest(Message message, IPEndPoint endPoint, UdpClient udpClient)
        {
            if (message.Type == MessageType.AssetReq)
            {
                try
                {
                    if(message.ComType == MessageComType.Info)
                    {
                        var scUID = message.Data;
                        // VX-04: only contracts this shop actually lists (was: any contract in the local DB).
                        if (!IsListedOnThisShop(scUID))
                            return;
                        var sc = SmartContractMain.SmartContractData.GetSmartContract(scUID);
                        if (sc == null)
                            return;

                        var assetList = await NFTAssetFileUtility.GetAssetListFromSmartContract(sc);

                        if (assetList.Count == 0)
                            return;

                        var assetListJson = JsonConvert.SerializeObject(assetList);
                        var dataPayload = $"{scUID}<|>{assetListJson}";

                        Message messageRes = new Message
                        {
                            Data = dataPayload,
                            Type = MessageType.AssetReq,
                            ComType = MessageComType.InfoResponse
                        };

                        await DSTClient.SendClientMessageFromShop(messageRes, endPoint, false);
                    }
                    //Asset Request - Requesting a specific asset.
                    if (message.ComType == MessageComType.Request)
                    {

                        var assetMessageDataArray = message.Data?.Split(',');
                        if(assetMessageDataArray != null && assetMessageDataArray.Length >= 4)
                        {
                            var uniqueId = assetMessageDataArray[0];
                            var asset = assetMessageDataArray[1];
                            var assetscUID = assetMessageDataArray[2];
                            var ackNumParse = int.TryParse(assetMessageDataArray[3], out int ackNum);

                            try
                            {
                                var _asset = asset;
                                if (asset.EndsWith(".pdf"))
                                {
                                    _asset = asset.Replace(".pdf", ".jpg");
                                }

                                // VX-04: unauthenticated datagrams used to reach the filesystem with a
                                // caller-chosen name and contract. Now: the sender must have completed
                                // the shop handshake, the contract must be listed on this shop, and the
                                // name must be one of that contract's thumbnail names. Path resolution is
                                // additionally confined to the asset folder (NFTAssetFileUtility).
                                if (ackNumParse && ackNum >= 0 &&
                                    Globals.ConnectedClients.ContainsKey(endPoint.ToString()) &&
                                    await IsListedAssetThumbnail(assetscUID, _asset))
                                {
                                    _ = AssetSendService.SendAsset(_asset, assetscUID, endPoint, udpClient, ackNum);
                                }
                            }
                            catch { }
                        }   
                        
                        //message.ReceivedTimestamp = TimeUtil.GetTime();
                    }

                }
                catch { }
            }
        }

        public static void ProcessBid(Message message, IPEndPoint endPoint, UdpClient udpClient)
        {
            if (message.Type == MessageType.Bid)
            {
                try
                {
                    if (message.ComType == MessageComType.Request)
                    {
                        var bid = JsonConvert.DeserializeObject<BidQueue>(message.Data);
                        if (bid == null)
                            return; //reject

                        bid.EndPoint = endPoint;
                        bid.BidSendReceive = BidSendReceive.Received;
                        bid.BidStatus = BidStatus.Received; // never trust a status set by the sender

                        // VX-10: the sender must have completed the shop handshake and the bidder must have
                        // signed this listing's purchase key and the exact price the shop would commit.
                        var bidListing = Listing.GetListingDb()?.Query().Where(x => x.Id == bid.ListingId).FirstOrDefault();
                        if (!Globals.ConnectedClients.ContainsKey(endPoint.ToString()) ||
                            DstBidAuthorization.Validate(bid, bidListing, isBuyNow: false, out _) != null)
                        {
                            var rejected = GenerateMessage(new Message
                            {
                                Type = MessageType.Bid,
                                ComType = MessageComType.Response,
                                Data = $"{bid.Id},{BidStatus.Rejected}",
                                ResponseMessage = true,
                                ResponseMessageId = message.Id,
                            }, false);
                            udpClient.Send(Encoding.UTF8.GetBytes(rejected), endPoint);
                            return;
                        }

                        Globals.BidQueue.Enqueue(bid);

                        Message responseMessage = new Message
                        {
                            Type = MessageType.Bid,
                            ComType = MessageComType.Response,
                            Data = $"{bid.Id},{BidStatus.Received}",
                            ResponseMessage = true,
                            ResponseMessageId = message.Id,
                        };

                        var messageJson = GenerateMessage(responseMessage, false);
                        var sendMessage = Encoding.UTF8.GetBytes(messageJson);
                        udpClient.Send(sendMessage, endPoint);
                    }
                }
                catch { }
                
                if(message.ComType == MessageComType.Response)
                {
                    try
                    {
                        var dataSplit = message.Data.Split(',');
                        Guid.TryParse(dataSplit[0], out Guid bidId);
                        var isEnumStringParsed = Enum.TryParse(dataSplit[1], true, out BidStatus bidStatus);

                        if(isEnumStringParsed)
                            Bid.ApplyShopResponse(bidId, bidStatus);
                    }
                    catch { }
                }
            }
        }

        public static void ProcessBuyNow(Message message, IPEndPoint endPoint, UdpClient udpClient)
        {
            if (message.Type == MessageType.Purchase)
            {
                try
                {
                    if (message.ComType == MessageComType.Request)
                    {
                        var bid = JsonConvert.DeserializeObject<BidQueue>(message.Data);
                        if (bid == null)
                            return; //reject

                        bid.EndPoint = endPoint;
                        bid.BidSendReceive = BidSendReceive.Received;
                        bid.BidStatus = BidStatus.Received; // never trust a status set by the sender

                        // VX-10: the sender must have completed the shop handshake and the bidder must have
                        // signed this listing's purchase key and the exact price the shop would commit.
                        var bidListing = Listing.GetListingDb()?.Query().Where(x => x.Id == bid.ListingId).FirstOrDefault();
                        if (!Globals.ConnectedClients.ContainsKey(endPoint.ToString()) ||
                            DstBidAuthorization.Validate(bid, bidListing, isBuyNow: true, out _) != null)
                        {
                            var rejected = GenerateMessage(new Message
                            {
                                Type = MessageType.Bid,
                                ComType = MessageComType.Response,
                                Data = $"{bid.Id},{BidStatus.Rejected}",
                                ResponseMessage = true,
                                ResponseMessageId = message.Id,
                            }, false);
                            udpClient.Send(Encoding.UTF8.GetBytes(rejected), endPoint);
                            return;
                        }

                        Globals.BuyNowQueue.Enqueue(bid);

                        Message responseMessage = new Message
                        {
                            Type = MessageType.Bid,
                            ComType = MessageComType.Response,
                            Data = $"{bid.Id},{BidStatus.Received}",
                            ResponseMessage = true,
                            ResponseMessageId = message.Id,
                        };

                        var messageJson = GenerateMessage(responseMessage, false);
                        var sendMessage = Encoding.UTF8.GetBytes(messageJson);
                        udpClient.Send(sendMessage, endPoint);
                    }
                }
                catch { }
                try
                {
                    if (message.ComType == MessageComType.Response)
                    {
                        var dataSplit = message.Data.Split(',');
                        Guid.TryParse(dataSplit[0], out Guid bidId);
                        var isEnumStringParsed = Enum.TryParse(dataSplit[1], true, out BidStatus bidStatus);

                        if (isEnumStringParsed)
                            Bid.ApplyShopResponse(bidId, bidStatus);
                    }
                }
                catch { }
            }
        }

        public static async Task Ping(Message message, IPEndPoint endPoint, UdpClient udpClient)
        {
            if (message.Type == MessageType.Ping)
            {
                try
                {
                    //Request receive. Expecting a response
                    if (message.ComType == MessageComType.Request)
                    {
                        var pingId = message.Data;
                        if(pingId != null )
                        {
                            for(int i = 0; i < 3; i++)
                            {
                                Message responseMessage = new Message
                                {
                                    Type = MessageType.Ping,
                                    ComType = MessageComType.Response,
                                    Data = pingId,
                                    ResponseMessage = true,
                                    ResponseMessageId = message.Id,
                                };

                                var messageJson = GenerateMessage(responseMessage, false);
                                var sendMessage = Encoding.UTF8.GetBytes(messageJson);
                                udpClient.Send(sendMessage, endPoint);

                                await Task.Delay(1000);
                            }
                        }
                        
                    }

                    if (message.ComType == MessageComType.Response)
                    {
                        Globals.ClientMessageDict.TryGetValue(message.ResponseMessageId, out var msg);
                        if(msg != null)
                        {
                            var pingId = message.Data;
                            if (Globals.PingResultDict.TryGetValue(pingId, out var value))
                            {
                                value.Item2 += 1;
                                value.Item1 = true;

                                Globals.PingResultDict[pingId] = value;

                                msg.HasReceivedResponse = true;
                                msg.MessageResponseReceivedTimestamp = TimeUtil.GetTime();
                                Globals.ClientMessageDict[message.ResponseMessageId] = msg;
                            }
                        }
                    }
                }
                catch { }
            }
        }

        public static string GenerateMessage(Message message, bool responseRequested)
        {
            var output = "";
            message.Build();

            // A reply is looked up by the id of the request it answers, never by its own, so only messages that may be
            // answered are kept. The table was never pruned: every reply the shop sent stayed in it for good.
            if (!message.ResponseMessage)
            {
                if (Globals.ClientMessageDict.Count >= MaxClientMessages)
                    PruneClientMessages(TimeUtil.GetTime());
                Globals.ClientMessageDict.TryAdd(message.Id, new MessageState { Message = message, MessageId = message.Id, MessageSentTimestamp = TimeUtil.GetTime() });
            }
            output = JsonConvert.SerializeObject(message);

            return output;
        }

        /// <summary>Sent messages kept for matching their responses. Past this, older ones are dropped.</summary>
        public const int MaxClientMessages = 10_000;

        /// <summary>How long a sent message is kept for matching its response.</summary>
        public const long ClientMessageTtlSeconds = 10 * 60;

        /// <summary>Drops sent messages older than <see cref="ClientMessageTtlSeconds"/>, then the oldest until below <see cref="MaxClientMessages"/>.</summary>
        internal static void PruneClientMessages(long now)
        {
            foreach (var kv in Globals.ClientMessageDict)
                if (now - kv.Value.MessageSentTimestamp > ClientMessageTtlSeconds)
                    Globals.ClientMessageDict.TryRemove(kv.Key, out _);

            var excess = Globals.ClientMessageDict.Count - MaxClientMessages + 1;
            if (excess <= 0)
                return;
            foreach (var key in Globals.ClientMessageDict.OrderBy(kv => kv.Value.MessageSentTimestamp).Take(excess).Select(kv => kv.Key).ToList())
                Globals.ClientMessageDict.TryRemove(key, out _);
        }
    }
}
