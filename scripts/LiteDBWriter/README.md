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

The check compares two builds with the committed assembly, then compares every file in both decompiled trees. It prints the differences in the five changed classes and the two new types. Any other changed file, including the project references, fails the check.

## What the writer waits for

`DiskWriterQueue` still owns the page queue, the stream and the page-writing method. `LogWriter.cs` supplies a single consumer for that queue. The writer takes a count of pages to flush before releasing the lock. Work that arrives while it drains does not move the completion point of an earlier wait. Waiting includes the flush even when the last page was already dequeued. The worker retires when idle under the same lock that starts it. A failure wakes the waiters and is reported again before a later write advances the log.

`LiteDatabase.WaitForLog()` asks an engine implementing `ILogWait` to finish earlier commits. A wrapper must forward this call. The engine refuses it inside a transaction on the calling thread. Calling it neither commits an open transaction nor forces a checkpoint. LiteDB retains its own checkpoint settings, locking, page and log formats.

A rollback can write to the same log to return pages allocated by an interrupted transaction. If that write fails, `TransactionService.Rollback` still discards writable buffers and disposes its snapshots. If an earlier flush fails after pages have moved to the readable queue, rollback leaves those pages with the queue. The normal cache checks still apply to a healthy writer. Both explicit and automatic rollback release the transaction in a `finally` block. A failure after the transaction has already been released propagates without releasing it twice.
