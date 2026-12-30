# Building LiteDB 5.0.15 with the log writer

Start at the root of the Core checkout. Use .NET SDK 6.0.428 and ILSpy command line 7.2.1.6856. The build uses the copy of Mono.Cecil in that SDK. No build tool is a dependency of the resulting LiteDB assembly. The input is the Core binary with the [full-size buffer change](../litedb-full-size-buffers.py) at `0a86bff7b`. The tool checks its SHA-256 and requires a new output file.

```sh
scratch=$(mktemp -d)
git show 0a86bff7b:Assemblies/LiteDB.dll > "$scratch/previous.dll"
dotnet build scripts/LiteDBWriter/LiteDBWriter.csproj -c Release -m:1 -p:UseSharedCompilation=false
dotnet build-server shutdown
dotnet scripts/LiteDBWriter/bin/Release/net6.0/LiteDBWriter.dll "$scratch/previous.dll" "$scratch/LiteDB.dll"
cmp "$scratch/LiteDB.dll" Assemblies/LiteDB.dll
```

For a full comparison, run the following command with `ilspycmd` on the path. The optional `--ilspy` argument accepts the full path to its executable or to `ilspycmd.dll`.

```sh
python3 scripts/LiteDBWriter/verify.py "$scratch/previous.dll"
```

The check compares two builds with the committed assembly, then compares every file in both decompiled trees. It prints the differences in the twelve changed classes and the two new types. Any other changed file, including the project references, fails the check.

## What the writer waits for

`DiskWriterQueue` still owns the page queue, the stream and the page-writing method. `LogWriter.cs` supplies a single consumer for that queue. The writer takes a count of pages to flush before releasing the lock. Work that arrives while it drains does not move the completion point of an earlier wait. Waiting includes the flush even when the last page was already dequeued. The worker retires when idle under the same lock that starts it. A failure wakes the waiters and is reported again before a later write advances the log.

`LiteDatabase.WaitForLog()` asks an engine implementing `ILogWait` to finish earlier commits. A wrapper must forward this call. The engine refuses it inside a transaction on the calling thread. Calling it neither commits an open transaction nor forces a checkpoint. LiteDB retains its checkpoint settings and page and log formats.

A rollback can write to the same log to return pages allocated by an interrupted transaction. If that write fails, `TransactionService.Rollback` still discards writable buffers and disposes its snapshots. If an earlier flush fails after pages have moved to the readable queue, rollback leaves those pages with the queue. The normal cache checks still apply to a healthy writer. Both explicit and automatic rollback release the transaction in a `finally` block. A failure after the transaction has already been released propagates without releasing it twice.

## Page reads and cleanup

The lookup in `MemoryCache.GetReadablePage` can overlap a cache extension while reading the stream. Before counting its share the reader locks just that buffer and confirms that the key still points to it. If the mapping changed it looks again. `Extend` holds the same buffer lock while checking the share count and removing an unused page. A writer copying a cached page confirms the source under that same lock and keeps the lock for the copy. If the mapping changed it looks again with the same destination. The stream read on a miss stays outside the lock. A reader releases a share with the existing interlocked decrement. The exclusive checkpoint detaches every readable page. Only a page with no users goes back to the free queue. Existing readers of a detached buffer can finish and the buffer then becomes collectible.

`WalIndexService.Clear` clears the read version and WAL entries. It keeps the transaction number because a transaction can have taken a number before entering the transaction lock. Recovery still reads transaction numbers from the log.

A failed page release leaves the first exception with the cleanup operation until it has tried the remaining pages. Rollback finishes the dirty and clean batches, closes each snapshot and marks the transaction aborted before reporting the error. This prevents a second release of the same pages. A read snapshot still releases its collection page and a write snapshot gives up its lock on the owning thread. Closing the database on another thread still discards the pending buffers without trying to exit a collection lock owned by the writer. The transaction releases its reader, the monitor removes the transaction and clears the thread slot, and the caller receives the original exception. Exceptions cannot leave the finalizer. The cache, transaction and restart cases run in `StoreLogWriterTests`.

## Allocating a returned page

A writer can start before another collection returns a page. The shared header then names a page that was still in use at the writer’s original read version. Allocation reads the free-list head at the latest confirmed version while holding the header. The transaction’s own dirty pages still take precedence. Ordinary reads and the system dump keep their snapshot version. An empty page cannot link to the header at page zero.

A commit that changes the header holds it until the corresponding log entries are confirmed. This keeps the free list and the version used for allocation in step. Rollback already holds the header through confirmation when returning new pages.

## Opening a collection or a query

A snapshot reads the log version and the collection page number together under the header lock. For a write, the collection lock is already held. The header lock ends before the page read or a call to create a collection. A commit that creates, removes or renames a collection keeps the header locked through confirmation, so the new page number cannot be paired with the older log version. Later reads still use the snapshot’s original version.

The transaction receives a snapshot only after the constructor returns. A failed open after lock acquisition disposes the snapshot inside the constructor. When a query fails during its first read, the caller has no reader to dispose. Remove the cursor if the iterator has not already done so. Only the query that opened a transaction releases it. A caller’s explicit transaction stays open.
