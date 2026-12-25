using System.IO.Compression;

namespace VerifiedXCore.Utilities
{
    public static class SmartContractUtility
    {
		public static byte[] Compress(byte[] bytes)
		{
			using (var memoryStream = new MemoryStream())
			{
				using (var gzipStream = new GZipStream(memoryStream, CompressionLevel.Optimal))
				{
					gzipStream.Write(bytes, 0, bytes.Length);
				}
				return memoryStream.ToArray();
			}
		}

		/// <summary>
		/// VX-20 (adjacent): smart contract code arrives inside transactions and is decompressed by every node during
		/// validation (deploy binding, state updates). It was unbounded, so one transaction carrying a GZip bomb could
		/// exhaust memory on every validator. The bound is deliberately generous (contract source is text, far smaller)
		/// and identical on every node, so a rejection is deterministic.
		/// </summary>
		public const int MaxDecompressedContractBytes = 64 * 1024 * 1024;

		public static byte[] Decompress(byte[] bytes)
		{
			UnpackForTests?.Invoke(bytes);
			using (var memoryStream = new MemoryStream(bytes))
			using (var decompressStream = new GZipStream(memoryStream, CompressionMode.Decompress))
			{
				return VerifiedXCore.Extensions.GenericExtensions.ReadBounded(decompressStream, MaxDecompressedContractBytes);
			}
		}

		/// <summary>
		/// Decompresses no more than <paramref name="maxBytes"/>: null as soon as the data unpacks to more, without reading
		/// the rest. Data that is not GZip throws, as with <see cref="Decompress"/>. Read in steps of the same size as there: of data that is
		/// too long and faulty within one step, the step tells which of the two is met first, so a block is judged by it.
		/// </summary>
		public static byte[]? DecompressAtMost(byte[] bytes, int maxBytes)
		{
			UnpackForTests?.Invoke(bytes);
			using var input = new MemoryStream(bytes);
			using var gzip = new GZipStream(input, CompressionMode.Decompress);
			var pool = System.Buffers.ArrayPool<byte>.Shared; // what is unpacked in vain (data faulty at its end) leaves no large arrays behind
			const int step = 81920;
			var (buffer, output, length) = (pool.Rent(step), pool.Rent(step), 0); // (a rented one can be longer)
			try
			{
				int read;
				while ((read = gzip.Read(buffer, 0, step)) > 0)
				{
					if (length + read > maxBytes) return null;
					if (length + read > output.Length)
					{
						var larger = pool.Rent(2 * (length + read));
						Buffer.BlockCopy(output, 0, larger, 0, length);
						pool.Return(output);
						output = larger;
					}
					Buffer.BlockCopy(buffer, 0, output, length, read);
					length += read;
				}
				return output.AsSpan(0, length).ToArray();
			}
			finally
			{
				pool.Return(buffer);
				pool.Return(output);
			}
		}

		/// <summary>Tests only: runs as contract code is about to be unpacked, with the packed data.</summary>
		internal static Action<byte[]>? UnpackForTests;

		public static IEnumerable<string> Split(string str, int chunkSize)
		{
			return Enumerable.Range(0, str.Length / chunkSize)
				.Select(i => str.Substring(i * chunkSize, chunkSize));
		}

		public static string Unsplit(IEnumerable<string> split)
        {
			var output = "";

			var textUnsplit = "";
			split.ToList().ForEach(x => {
				textUnsplit += x;
			});

			output = textUnsplit;

			return output;
        }
	}
}
