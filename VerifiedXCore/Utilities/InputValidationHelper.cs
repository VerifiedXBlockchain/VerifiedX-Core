using System.Text.RegularExpressions;
using System.Collections.Concurrent;
using VerifiedXCore.Models;
using VerifiedXCore.Data;
using VerifiedXCore.Services;

namespace VerifiedXCore.Utilities
{
    /// <summary>
    /// HAL-15 Security Fix: Input validation helper for P2P validator communications
    /// Provides validation and sanitization for handshake headers and NetworkValidator fields
    /// </summary>
    public static class InputValidationHelper
    {
        #region Constants - Field Length Limits
        
        // Handshake header limits
        public const int MAX_USERNAME_LENGTH = 50;
        public const int MAX_PUBLIC_KEY_LENGTH = 130;
        public const int MAX_ADDRESS_LENGTH = 42;
        public const int MAX_IP_ADDRESS_LENGTH = 45; // IPv6 support
        public const int MAX_SIGNATURE_LENGTH = 512;
        public const int MAX_SIGNATURE_MESSAGE_LENGTH = 300;
        public const int MAX_UNIQUE_NAME_LENGTH = 50;
        public const int MAX_NONCE_LENGTH = 64;
        public const int MAX_WALLET_VERSION_LENGTH = 20;
        
        // Collection limits
        public const int MAX_VALIDATOR_LIST_SIZE = 2000;
        public const int MAX_VALIDATOR_BROADCAST_SIZE = 2000;
        
        // HAL-20 Fix: Block validation configuration
        public const int MAX_TIMESTAMP_DRIFT_SECONDS = 300; // 5 minutes
        public const int RECENT_BLOCKS_CACHE_RETENTION_SECONDS = 600; // 10 minutes
        /// <summary>A block hash is a SHA-256 in hex; a block carrying a longer one is refused before its hash is remembered.</summary>
        public const int MAX_BLOCK_HASH_LENGTH = 64;
        /// <summary>The most block hashes remembered at once. A full cache remembers no more until entries expire.</summary>
        public const int MAX_RECENT_BLOCKS = 4096;
        
        #endregion

        #region HAL-20 Fix: Recently Seen Blocks Cache
        
        // Cache for recently seen blocks to prevent duplicate processing
        private static readonly ConcurrentDictionary<string, long> _recentlySeenBlocks = new ConcurrentDictionary<string, long>();
        private static readonly object _cacheCleanupLock = new object();
        private static DateTime _lastCacheCleanup = DateTime.UtcNow;
        private static readonly object _cacheAddLock = new object();
        private static long _lastFullCacheSweep;

        internal static int RecentlySeenBlockCount => _recentlySeenBlocks.Count;
        internal static void ClearRecentlySeenBlocksForTests() => _recentlySeenBlocks.Clear();
        
        #endregion

        #region Handshake Header Validation

        /// <summary>
        /// Validates handshake headers from P2P connection
        /// </summary>
        public static HandshakeValidationResult ValidateHandshakeHeaders(
            string address, 
            string time, 
            string uName, 
            string publicKey, 
            string signature, 
            string walletVersion, 
            string nonce)
        {
            var result = new HandshakeValidationResult { IsValid = true };
            var errors = new List<string>();

            // Validate address - basic length and dangerous character check
            if (string.IsNullOrWhiteSpace(address))
            {
                errors.Add("Address is null or empty");
                result.IsValid = false;
            }
            else if (address.Length > MAX_ADDRESS_LENGTH)
            {
                errors.Add($"Address length ({address.Length}) exceeds maximum ({MAX_ADDRESS_LENGTH})");
                result.IsValid = false;
            }
            else if (address.Contains("<") || address.Contains(">") || address.Contains("&"))
            {
                errors.Add("Address contains invalid characters");
                result.IsValid = false;
            }

            // Validate time (numeric)
            if (string.IsNullOrWhiteSpace(time) || !long.TryParse(time, out _))
            {
                errors.Add("Time field is invalid or missing");
                result.IsValid = false;
            }

            // Validate uName (optional but if present must be valid)
            if (!string.IsNullOrWhiteSpace(uName) && uName.Length > MAX_USERNAME_LENGTH)
            {
                errors.Add($"Username length ({uName.Length}) exceeds maximum ({MAX_USERNAME_LENGTH})");
                result.IsValid = false;
            }

            // Validate publicKey
            if (string.IsNullOrWhiteSpace(publicKey))
            {
                errors.Add("PublicKey is null or empty");
                result.IsValid = false;
            }
            else if (publicKey.Length > MAX_PUBLIC_KEY_LENGTH)
            {
                errors.Add($"PublicKey length ({publicKey.Length}) exceeds maximum ({MAX_PUBLIC_KEY_LENGTH})");
                result.IsValid = false;
            }

            // Validate signature
            if (string.IsNullOrWhiteSpace(signature))
            {
                errors.Add("Signature is null or empty");
                result.IsValid = false;
            }
            else if (signature.Length > MAX_SIGNATURE_LENGTH)
            {
                errors.Add($"Signature length ({signature.Length}) exceeds maximum ({MAX_SIGNATURE_LENGTH})");
                result.IsValid = false;
            }

            // Validate walletVersion (optional)
            if (!string.IsNullOrWhiteSpace(walletVersion) && walletVersion.Length > MAX_WALLET_VERSION_LENGTH)
            {
                errors.Add($"WalletVersion length ({walletVersion.Length}) exceeds maximum ({MAX_WALLET_VERSION_LENGTH})");
                result.IsValid = false;
            }

            // Validate nonce
            if (string.IsNullOrWhiteSpace(nonce))
            {
                errors.Add("Nonce is null or empty");
                result.IsValid = false;
            }
            else if (nonce.Length > MAX_NONCE_LENGTH)
            {
                errors.Add($"Nonce length ({nonce.Length}) exceeds maximum ({MAX_NONCE_LENGTH})");
                result.IsValid = false;
            }

            result.Errors = errors;
            return result;
        }

        #endregion

        #region Block Header Validation (HAL-20 Fix)

        /// <summary>
        /// HAL-20 Fix: Fast pre-validation of block headers to prevent DoS attacks
        /// Validates version, timestamp drift, parent hash existence, and duplicate detection
        /// </summary>
        public static BlockHeaderValidationResult ValidateBlockHeaders(Block block, string sourceIP = "unknown")
        {
            var result = new BlockHeaderValidationResult { IsValid = true };

            try
            {
                if (block == null)
                {
                    result.IsValid = false;
                    result.ErrorMessage = "Block is null";
                    return result;
                }

                // 1. Version validation
                var expectedVersion = BlockVersionUtility.GetBlockVersion(block.Height);
                if (block.Version != expectedVersion)
                {
                    result.IsValid = false;
                    result.ErrorMessage = $"Invalid block version {block.Version}, expected {expectedVersion}";
                    ErrorLogUtility.LogError($"HAL-20 Security: {result.ErrorMessage} from {sourceIP}", "InputValidationHelper.ValidateBlockHeaders()");
                    return result;
                }

                if (block.Hash != null && block.Hash.Length > MAX_BLOCK_HASH_LENGTH)
                {
                    result.IsValid = false;
                    result.ErrorMessage = $"Block hash is {block.Hash.Length} characters, longer than a block hash is";
                    ErrorLogUtility.LogError($"HAL-20 Security: {result.ErrorMessage} from {sourceIP}", "InputValidationHelper.ValidateBlockHeaders()");
                    return result;
                }

                // 2. Timestamp drift validation
                var currentTime = TimeUtil.GetTime();
                var timeDrift = Math.Abs(currentTime - block.Timestamp);
                
                if (timeDrift > MAX_TIMESTAMP_DRIFT_SECONDS)
                {
                    result.IsValid = false;
                    result.ErrorMessage = $"Block timestamp drift {timeDrift}s exceeds maximum allowed {MAX_TIMESTAMP_DRIFT_SECONDS}s";
                    ErrorLogUtility.LogError($"HAL-20 Security: {result.ErrorMessage} from {sourceIP}", "InputValidationHelper.ValidateBlockHeaders()");
                    return result;
                }

                // 3. A height this node has: late, not the next block. Nothing is looked up for it.
                var tip = Globals.LastBlock;
                if (block.Height != 0 && block.Height <= tip.Height)
                {
                    result.IsValid = false;
                    result.IsDuplicate = true;
                    result.ErrorMessage = $"Block {block.Height} is not above this node's tip {tip.Height}";
                    return result;
                }

                // 4. Parent hash existence validation
                if (!ValidateParentHashExists(block, tip))
                {
                    result.IsValid = false;
                    result.IsParentHashMismatch = true;
                    result.ErrorMessage = "Parent hash does not exist in blockchain or block queue";
                    ErrorLogUtility.LogError($"HAL-20 Security: {result.ErrorMessage} from {sourceIP}", "InputValidationHelper.ValidateBlockHeaders()");
                    return result;
                }

                // 5. Duplicate detection: a sender brings a block once. The block's hash alone does not tell two copies apart (it covers
                // neither how the transactions are written nor the certificate), so the next sender's is looked at too. A block
                // taken is not above the tip any more (3).
                var brought = string.IsNullOrWhiteSpace(block.Hash) ? block.Hash : $"{block.Hash}@{RemoteIp.Source(sourceIP)}";
                if (IsRecentlySeenBlock(brought))
                {
                    result.IsValid = false;
                    result.IsDuplicate = true;
                    result.ErrorMessage = "Block already processed recently";
                    ErrorLogUtility.LogError($"HAL-20 Security: {result.ErrorMessage} from {sourceIP}", "InputValidationHelper.ValidateBlockHeaders()");
                    return result;
                }

                // Add to recently seen cache only if valid
                AddToRecentlySeenBlocks(brought);

                // Cleanup old cache entries periodically
                CleanupRecentlySeenBlocksCache();

                return result;
            }
            catch (Exception ex)
            {
                var errorMsg = $"Exception during block header validation: {ex.Message}";
                ErrorLogUtility.LogError($"HAL-20 Security: {errorMsg} from {sourceIP}", "InputValidationHelper.ValidateBlockHeaders()");
                result.IsValid = false;
                result.ErrorMessage = errorMsg;
                return result;
            }
        }

        /// <summary>
        /// Validates that the parent of a block above the tip is the tip, or is in the block queue
        /// </summary>
        private static bool ValidateParentHashExists(Block block, Block tip)
        {
            try
            {
                if (block.Height == 0)
                {
                    // Genesis block - no parent required
                    return true;
                }

                var expectedPrevHeight = block.Height - 1;

                // Check if the parent is the tip
                if (tip.Height == expectedPrevHeight && tip.Hash == block.PrevHash)
                {
                    return true;
                }

                // Check if parent exists in the network block queue
                if (Globals.NetworkBlockQueue.TryGetValue(expectedPrevHeight, out var queuedParent))
                {
                    if (queuedParent.Hash == block.PrevHash)
                    {
                        return true;
                    }
                }

                return false;
            }
            catch
            {
                return false;
            }
        }

        /// <summary>
        /// Checks if a block hash has been seen recently
        /// </summary>
        private static bool IsRecentlySeenBlock(string blockHash)
        {
            if (string.IsNullOrWhiteSpace(blockHash))
                return false;

            return _recentlySeenBlocks.ContainsKey(blockHash);
        }

        /// <summary>
        /// Adds a block hash to the recently seen cache
        /// </summary>
        private static void AddToRecentlySeenBlocks(string blockHash)
        {
            if (string.IsNullOrWhiteSpace(blockHash))
                return;

            var currentTime = TimeUtil.GetTime();
            // The room check and the insert are one step, so calls arriving together cannot pass the limit between them.
            lock (_cacheAddLock)
            {
                if (_recentlySeenBlocks.Count >= MAX_RECENT_BLOCKS)
                {
                    // A full cache is swept for expired entries at most once a second.
                    if (currentTime != _lastFullCacheSweep)
                    {
                        _lastFullCacheSweep = currentTime;
                        RemoveExpiredRecentlySeenBlocks();
                    }
                    if (_recentlySeenBlocks.Count >= MAX_RECENT_BLOCKS)
                        return;
                }

                _recentlySeenBlocks.TryAdd(blockHash, currentTime);
            }
        }

        /// <summary>
        /// Periodically cleans up expired entries from the recently seen blocks cache
        /// </summary>
        private static void CleanupRecentlySeenBlocksCache()
        {
            // Only cleanup every 60 seconds to avoid performance impact
            lock (_cacheCleanupLock)
            {
                if ((DateTime.UtcNow - _lastCacheCleanup).TotalSeconds < 60)
                    return;

                _lastCacheCleanup = DateTime.UtcNow;
            }

            RemoveExpiredRecentlySeenBlocks();
        }

        private static void RemoveExpiredRecentlySeenBlocks()
        {
            var currentTime = TimeUtil.GetTime();
            var expiredKeys = _recentlySeenBlocks
                .Where(kvp => currentTime - kvp.Value > RECENT_BLOCKS_CACHE_RETENTION_SECONDS)
                .Select(kvp => kvp.Key)
                .ToList();

            foreach (var key in expiredKeys)
            {
                _recentlySeenBlocks.TryRemove(key, out _);
            }
        }

        #endregion

        #region NetworkValidator Validation

        /// <summary>
        /// Limits validator list to maximum broadcast size to prevent memory exhaustion
        /// </summary>
        public static List<NetworkValidator> LimitValidatorListForBroadcast(List<NetworkValidator> validators)
        {
            const int maxValidators = 2000; // Reasonable limit for broadcast
            
            if (validators?.Count > maxValidators)
            {
                return validators.Take(maxValidators).ToList();
            }
            
            return validators ?? new List<NetworkValidator>();
        }

        /// <summary>
        /// HAL-19 Fix: Validates block size for DoS protection
        /// </summary>
        public static (bool IsValid, string ErrorMessage) ValidateBlockSize(Block block, string sourceIP = "unknown")
        {
            try
            {
                if (block == null)
                {
                    return (false, "Block is null");
                }

                // The size is also measured here, as the gossip path measures it (BlockStaging.LocalSize): the carried Size
                // field is whatever the sender wrote, so a block carrying a small Size passed at any length.
                // A block without its transaction list cannot be serialized; it is refused by validation and keeps the carried figure here.
                var size = block.Transactions == null ? block.Size : Math.Max(block.Size, VerifiedXCore.Services.BlockStaging.LocalSize(block));
                if (size > Globals.MaxBlockSizeBytes)
                {
                    var errorMsg = $"Block size {size} bytes exceeds maximum allowed {Globals.MaxBlockSizeBytes} bytes";
                    ErrorLogUtility.LogError($"HAL-19 Security: {errorMsg} from {sourceIP}", "InputValidationHelper.ValidateBlockSize()");
                    return (false, errorMsg);
                }

                // Additional sanity checks
                if (block.Size < 0)
                {
                    return (false, "Block size cannot be negative");
                }

                // Check for reasonable minimum size (at least basic block structure)
                const int minBlockSize = 100; // Basic block header should be at least this size
                if (block.Size < minBlockSize)
                {
                    return (false, $"Block size {block.Size} is suspiciously small (minimum: {minBlockSize} bytes)");
                }

                return (true, string.Empty);
            }
            catch (Exception ex)
            {
                var errorMsg = $"Exception during block size validation: {ex.Message}";
                ErrorLogUtility.LogError($"HAL-19 Security: {errorMsg} from {sourceIP}", "InputValidationHelper.ValidateBlockSize()");
                return (false, errorMsg);
            }
        }

        /// <summary>
        /// Validates a single NetworkValidator object
        /// </summary>
        public static NetworkValidatorValidationResult ValidateNetworkValidator(NetworkValidator validator)
        {
            var result = new NetworkValidatorValidationResult { IsValid = true };
            var errors = new List<string>();

            if (validator == null)
            {
                result.IsValid = false;
                result.Errors = new List<string> { "NetworkValidator is null" };
                return result;
            }

            // Validate Address
            if (string.IsNullOrWhiteSpace(validator.Address))
            {
                errors.Add("Address is null or empty");
                result.IsValid = false;
            }
            else if (validator.Address.Length > MAX_ADDRESS_LENGTH)
            {
                errors.Add($"Address length ({validator.Address.Length}) exceeds maximum ({MAX_ADDRESS_LENGTH})");
                result.IsValid = false;
            }

            // Validate IPAddress - basic validation
            if (!ValidateIPAddress(validator.IPAddress, errors))
                result.IsValid = false;

            // Validate UniqueName (optional)
            if (!string.IsNullOrWhiteSpace(validator.UniqueName) && validator.UniqueName.Length > MAX_UNIQUE_NAME_LENGTH)
            {
                errors.Add($"UniqueName length ({validator.UniqueName.Length}) exceeds maximum ({MAX_UNIQUE_NAME_LENGTH})");
                result.IsValid = false;
            }

            // Validate PublicKey
            if (string.IsNullOrWhiteSpace(validator.PublicKey))
            {
                errors.Add("PublicKey is null or empty");
                result.IsValid = false;
            }
            else if (validator.PublicKey.Length > MAX_PUBLIC_KEY_LENGTH)
            {
                errors.Add($"PublicKey length ({validator.PublicKey.Length}) exceeds maximum ({MAX_PUBLIC_KEY_LENGTH})");
                result.IsValid = false;
            }

            // Validate Signature
            if (string.IsNullOrWhiteSpace(validator.Signature))
            {
                errors.Add("Signature is null or empty");
                result.IsValid = false;
            }
            else if (validator.Signature.Length > MAX_SIGNATURE_LENGTH)
            {
                errors.Add($"Signature length ({validator.Signature.Length}) exceeds maximum ({MAX_SIGNATURE_LENGTH})");
                result.IsValid = false;
            }

            // Validate SignatureMessage
            if (string.IsNullOrWhiteSpace(validator.SignatureMessage))
            {
                errors.Add("SignatureMessage is null or empty");
                result.IsValid = false;
            }
            else if (validator.SignatureMessage.Length > MAX_SIGNATURE_MESSAGE_LENGTH)
            {
                errors.Add($"SignatureMessage length ({validator.SignatureMessage.Length}) exceeds maximum ({MAX_SIGNATURE_MESSAGE_LENGTH})");
                result.IsValid = false;
            }

            result.Errors = errors;
            return result;
        }

        /// <summary>
        /// Validates a list of NetworkValidators with size constraints
        /// </summary>
        public static NetworkValidatorListValidationResult ValidateNetworkValidatorList(List<NetworkValidator> validators)
        {
            var result = new NetworkValidatorListValidationResult { IsValid = true };
            var errors = new List<string>();

            if (validators == null)
            {
                result.IsValid = false;
                result.Errors = new List<string> { "Validator list is null" };
                return result;
            }

            // Check list size
            if (validators.Count > MAX_VALIDATOR_LIST_SIZE)
            {
                errors.Add($"Validator list size ({validators.Count}) exceeds maximum allowed ({MAX_VALIDATOR_LIST_SIZE})");
                result.IsValid = false;
                result.ShouldTruncate = true;
                result.TruncatedList = validators.Take(MAX_VALIDATOR_LIST_SIZE).ToList();
            }

            // Validate individual validators (sample first 10 for performance)
            var validatorsToCheck = validators.Take(10).ToList();
            int invalidCount = 0;

            foreach (var validator in validatorsToCheck)
            {
                var validatorResult = ValidateNetworkValidator(validator);
                if (!validatorResult.IsValid)
                {
                    invalidCount++;
                    if (invalidCount <= 3) // Only report first 3 errors
                    {
                        errors.Add($"Validator {validator?.Address ?? "unknown"}: {string.Join(", ", validatorResult.Errors)}");
                    }
                }
            }

            if (invalidCount > 3)
            {
                errors.Add($"... and {invalidCount - 3} more validators with validation errors");
            }

            if (invalidCount > validatorsToCheck.Count / 2)
            {
                result.IsValid = false;
            }

            result.Errors = errors;
            return result;
        }

        #endregion

        #region Utility Methods

        /// <summary>
        /// FIND-007 Fix: Validates IP address format - basic length and character check
        /// NOTE: This is the OLD validation method - use ValidateValidatorIPAddress for vBTC validators
        /// </summary>
        private static bool ValidateIPAddress(string ipAddress, List<string> errors)
        {
            if (string.IsNullOrWhiteSpace(ipAddress))
            {
                errors.Add("IPAddress is null or empty");
                return false;
            }

            if (ipAddress.Length > MAX_IP_ADDRESS_LENGTH)
            {
                errors.Add($"IPAddress length ({ipAddress.Length}) exceeds maximum ({MAX_IP_ADDRESS_LENGTH})");
                return false;
            }

            // Basic sanity check - just ensure it's not obviously malicious
            if (ipAddress.Contains("<") || ipAddress.Contains(">") || ipAddress.Contains("&"))
            {
                errors.Add("IPAddress contains invalid characters");
                return false;
            }

            return true;
        }

        /// <summary>
        /// FIND-007 Fix: Validates vBTC V2 validator IP addresses with strict SSRF protection
        /// Only allows public IPv4/IPv6 addresses - rejects loopback, link-local, private ranges, and DNS names
        /// </summary>
        /// <param name="ipAddress">The IP address string to validate</param>
        /// <param name="errorMessage">Output error message if validation fails</param>
        /// <returns>True if valid public IP, false otherwise</returns>
        public static bool ValidateValidatorIPAddress(string ipAddress, out string errorMessage)
        {
            errorMessage = string.Empty;

            // 1. Null/empty check
            if (string.IsNullOrWhiteSpace(ipAddress))
            {
                errorMessage = "IP address cannot be null or empty";
                return false;
            }

            // 2. Length check
            if (ipAddress.Length > MAX_IP_ADDRESS_LENGTH)
            {
                errorMessage = $"IP address length ({ipAddress.Length}) exceeds maximum ({MAX_IP_ADDRESS_LENGTH})";
                return false;
            }

            // 3. Parse as IP address (rejects DNS names, malformed IPs)
            if (!System.Net.IPAddress.TryParse(ipAddress, out var parsedIP))
            {
                errorMessage = "Invalid IP address format. Must be a valid IPv4 or IPv6 address literal (DNS names not allowed)";
                return false;
            }

            // 4. Reject IPv6 (optional - for simplicity, only allow IPv4 for now)
            // If you want to support IPv6, remove this check
            if (parsedIP.AddressFamily == System.Net.Sockets.AddressFamily.InterNetworkV6)
            {
                errorMessage = "IPv6 addresses are not supported for validators. Please use IPv4";
                return false;
            }

            // 5. Get byte representation for range checks
            byte[] ipBytes = parsedIP.GetAddressBytes();

            // 6. Reject loopback (127.0.0.0/8 for IPv4, ::1 for IPv6)
            if (System.Net.IPAddress.IsLoopback(parsedIP))
            {
                errorMessage = "Loopback addresses (127.x.x.x) are not allowed";
                return false;
            }

            // 7. Reject link-local addresses (169.254.0.0/16 for IPv4, fe80::/10 for IPv6)
            if (IsLinkLocal(parsedIP, ipBytes))
            {
                errorMessage = "Link-local addresses (169.254.x.x) are not allowed";
                return false;
            }

            // 8. Reject private IP ranges (RFC 1918)
            if (IsPrivateIPRange(ipBytes))
            {
                errorMessage = "Private IP addresses (10.x.x.x, 172.16-31.x.x, 192.168.x.x) are not allowed. Validators must use public IPs";
                return false;
            }

            // 9. Reject multicast (224.0.0.0/4)
            if (ipBytes[0] >= 224 && ipBytes[0] <= 239)
            {
                errorMessage = "Multicast addresses (224.x.x.x - 239.x.x.x) are not allowed";
                return false;
            }

            // 10. Reject broadcast and reserved ranges
            if (ipBytes[0] == 0 || ipBytes[0] >= 240)
            {
                errorMessage = "Reserved IP address ranges are not allowed";
                return false;
            }

            // All checks passed - this is a valid public IP
            return true;
        }

        /// <summary>
        /// FIND-007 Fix: Checks if IP is in link-local range
        /// </summary>
        private static bool IsLinkLocal(System.Net.IPAddress ip, byte[] ipBytes)
        {
            if (ip.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork)
            {
                // IPv4: 169.254.0.0/16
                return ipBytes[0] == 169 && ipBytes[1] == 254;
            }
            else if (ip.AddressFamily == System.Net.Sockets.AddressFamily.InterNetworkV6)
            {
                // IPv6: fe80::/10
                return ipBytes[0] == 0xfe && (ipBytes[1] & 0xc0) == 0x80;
            }
            return false;
        }

        /// <summary>
        /// FIND-007 Fix: Checks if IPv4 address is in private ranges (RFC 1918)
        /// </summary>
        private static bool IsPrivateIPRange(byte[] ipBytes)
        {
            // 10.0.0.0/8
            if (ipBytes[0] == 10)
                return true;

            // 172.16.0.0/12 (172.16.0.0 - 172.31.255.255)
            if (ipBytes[0] == 172 && ipBytes[1] >= 16 && ipBytes[1] <= 31)
                return true;

            // 192.168.0.0/16
            if (ipBytes[0] == 192 && ipBytes[1] == 168)
                return true;

            return false;
        }

        /// <summary>
        /// Reads the address another node gave for a caster or validator: true, with <paramref name="ip"/> in dotted
        /// form, when the text is an IPv4 address and nothing else once a leading "::ffff:" is dropped, and the address
        /// is a public one (<see cref="ValidateValidatorIPAddress"/>, the rule a validator's liveness check already
        /// holds its address to): never this machine, a private or link-local network, or an unspecified, multicast or
        /// reserved address. The address is written between "http://" and the port of the requests this node sends that
        /// peer, so a host name, a port, a path or any other text is not one this node stores or dials, and neither is
        /// an address that would send those requests to this node's own services or to a host on its own network.
        /// The same on every network. An address read from a connection reads as itself.
        /// </summary>
        public static bool TryGetPeerIP(string? peerIP, out string ip)
        {
            ip = peerIP ?? "";
            if (ip.StartsWith("::ffff:", StringComparison.Ordinal))
                ip = ip.Substring("::ffff:".Length);
            if (ip.Length > MAX_IP_ADDRESS_LENGTH || !System.Net.IPAddress.TryParse(ip, out var parsed)
                || parsed.AddressFamily != System.Net.Sockets.AddressFamily.InterNetwork)
            {
                ip = "";
                return false;
            }
            ip = parsed.ToString();
            if (PeersOnLocalAddressesForTests || ValidateValidatorIPAddress(ip, out _))
                return true;
            ip = "";
            return false;
        }

        /// <summary>
        /// Tests only: a peer's address may also be this machine or a private network. Tests give made-up casters and
        /// validators such addresses, and some listen on this machine as one.
        /// </summary>
        internal static bool PeersOnLocalAddressesForTests;

        /// <summary>Whether <see cref="TryGetPeerIP"/> reads the text as an address.</summary>
        public static bool IsPeerIPAddress(string? peerIP) => TryGetPeerIP(peerIP, out _);

        /// <summary>
        /// Sanitizes a string by removing potentially dangerous characters
        /// </summary>
        public static string SanitizeString(string input, int maxLength)
        {
            if (string.IsNullOrWhiteSpace(input))
                return string.Empty;

            // Remove dangerous characters
            var sanitized = input
                .Replace("<", "")
                .Replace(">", "")
                .Replace("&", "")
                .Replace("\"", "")
                .Replace("'", "");

            // Remove control characters
            sanitized = Regex.Replace(sanitized, @"[\x00-\x1F\x7F]", "");

            // Truncate if necessary
            if (sanitized.Length > maxLength)
                sanitized = sanitized.Substring(0, maxLength);

            return sanitized;
        }

        /// <summary>
        /// Limits and prioritizes validator list for broadcasting with advanced sorting
        /// </summary>
        public static List<NetworkValidator> LimitAndPrioritizeValidatorListAdvanced(List<NetworkValidator> validators)
        {
            if (validators == null || validators.Count <= MAX_VALIDATOR_BROADCAST_SIZE)
                return validators ?? new List<NetworkValidator>();

            // Priority order: 
            // 1. Lower CheckFailCount (more reliable)
            // 2. More ConfirmingSources (more trusted)
            // 3. Recent activity (by FirstAdvertised)
            var prioritized = validators
                .OrderBy(v => v.CheckFailCount)
                .ThenByDescending(v => v.ConfirmingSources?.Count ?? 0)
                .ThenByDescending(v => v.FirstAdvertised)
                .Take(MAX_VALIDATOR_BROADCAST_SIZE)
                .ToList();

            return prioritized;
        }

        #endregion

        #region Result Classes

        public class HandshakeValidationResult
        {
            public bool IsValid { get; set; }
            public List<string> Errors { get; set; } = new List<string>();
        }

        public class NetworkValidatorValidationResult
        {
            public bool IsValid { get; set; }
            public List<string> Errors { get; set; } = new List<string>();
        }

        public class NetworkValidatorListValidationResult
        {
            public bool IsValid { get; set; }
            public List<string> Errors { get; set; } = new List<string>();
            public bool ShouldTruncate { get; set; }
            public List<NetworkValidator> TruncatedList { get; set; } = new List<NetworkValidator>();
        }

        public class BlockHeaderValidationResult
        {
            public bool IsValid { get; set; }
            public string ErrorMessage { get; set; } = string.Empty;
            public bool IsDuplicate { get; set; }
            /// <summary>FORK-FIX: True when failure is due to parent hash not existing in our chain.
            /// This is a fork symptom, not an attack — the sender is on the correct chain and we are not.
            /// Callers should NOT ban for this reason.</summary>
            public bool IsParentHashMismatch { get; set; }
        }

        #endregion
    }
}
