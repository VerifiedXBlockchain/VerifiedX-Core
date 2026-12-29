using System.Security.Cryptography;
using Mono.Cecil;
using Mono.Cecil.Cil;
using static Mono.Cecil.Cil.OpCodes;

// Bind the two types in LogWriter.cs to the shipped queue. Retain the existing page
// writer and Stream.FlushToDisk. The final patches cover the cache and transaction lifetime.
const string original = "568896CEF8550BC34B2A815DF326A3B900DA4938EF314D899FC7C55DF1A07CDF";
if (args.Length != 2) throw new ArgumentException("Supply the previous LiteDB.dll and a separate output file.");
var input = File.ReadAllBytes(args[0]);
if (Convert.ToHexString(SHA256.HashData(input)) != original)
    throw new InvalidDataException("Expected the shipped LiteDB 5.0.15 with full-size buffers.");

using var module = ModuleDefinition.ReadModule(new MemoryStream(input));
using var source = ModuleDefinition.ReadModule(typeof(Program).Assembly.Location);
var writer = Include("LiteDB.Engine.LogWriter");
var wait = Include("LiteDB.Engine.ILogWait");
var queue = module.GetType("LiteDB.Engine.DiskWriterQueue");
var disk = module.GetType("LiteDB.Engine.DiskService");
var engine = module.GetType("LiteDB.Engine.LiteEngine");
var database = module.GetType("LiteDB.LiteDatabase");

var drain = Method(queue, "ExecuteQueue");
var dequeue = Call(drain, "TryDequeue");
var flush = Call(drain, "FlushToDisk");
var ensure = Call(Method(queue, "EnqueuePage"), "ENSURE");
var shares = Field(module.GetType("LiteDB.Engine.PageBuffer"), "ShareCounter");
var page = drain.Body.Variables.Single(v => v.VariableType.Name == "PageBuffer");
var log = new FieldDefinition("_writer", FieldAttributes.Private | FieldAttributes.InitOnly, writer);
queue.Fields.Remove(Field(queue, "_task"));
queue.Fields.Remove(Field(queue, "_running"));
queue.Fields.Add(log);

// Bind the existing page operations as callbacks. Only the writer dequeues.
var il = Replace(drain);
drain.Body.Variables.Add(page);
il.Emit(Ldarg_0);
il.Emit(Ldfld, Field(queue, "_queue"));
il.Emit(Ldloca, page);
il.Emit(Callvirt, dequeue);
il.Emit(Ldstr, "missing queued log page");
il.Emit(OpCodes.Call, ensure);
il.Emit(Ldarg_0);
il.Emit(Ldloc, page);
il.Emit(OpCodes.Call, Method(queue, "WritePageToStream"));
il.Emit(Ret);
var flushLog = AddVoid(queue, "FlushLog", MethodAttributes.Private);
il = flushLog.Body.GetILProcessor();
il.Emit(Ldarg_0);
il.Emit(Ldfld, Field(queue, "_stream"));
il.Emit(OpCodes.Call, flush);
il.Emit(Ret);

var ctor = Method(queue, ".ctor");
il = ctor.Body.GetILProcessor();
il.Remove(ctor.Body.Instructions.Single(i => i.OpCode == Ret));
il.Emit(Ldarg_0);
var build = Method(writer, ".ctor");
Bind(il, Method(queue, "get_Length"), build.Parameters[0].ParameterType);
Bind(il, drain, build.Parameters[1].ParameterType);
Bind(il, flushLog, build.Parameters[2].ParameterType);
il.Emit(Newobj, build);
il.Emit(Stfld, log);
il.Emit(Ret);

foreach (var name in new[] { "Run", "Wait", "Dispose" })
{
    il = Replace(Method(queue, name));
    il.Emit(Ldarg_0);
    il.Emit(Ldfld, log);
    il.Emit(Callvirt, Method(writer, name));
    il.Emit(Ret);
}

// Fail before the store increments its log length or makes a page readable.
var check = AddVoid(queue, "ThrowIfFailed", MethodAttributes.Assembly);
il = check.Body.GetILProcessor();
il.Emit(Ldarg_0);
il.Emit(Ldfld, log);
il.Emit(Callvirt, Method(writer, "ThrowIfFailed"));
il.Emit(Ret);
var write = Method(disk, "WriteAsync");
il = write.Body.GetILProcessor();
var first = write.Body.Instructions.First();
il.InsertBefore(first, Instruction.Create(Ldarg_0));
il.InsertBefore(first, Instruction.Create(OpCodes.Call, Method(disk, "get_Queue")));
il.InsertBefore(first, Instruction.Create(Callvirt, check));

// Stop a write before it can start allocating pages or join a transaction on a failed log.
// Rollback of a new collection can itself need the log to return newly allocated pages.
// The lazy queue must stay unopened for an engine that has not written yet.
var ready = AddVoid(disk, "CheckWriter", MethodAttributes.Assembly);
il = ready.Body.GetILProcessor();
var done = Instruction.Create(Ret);
il.Emit(Ldarg_0);
il.Emit(Ldfld, Field(disk, "_queue"));
il.Emit(Callvirt, Call(Method(disk, "Dispose"), "get_IsValueCreated"));
il.Emit(Brfalse, done);
il.Emit(Ldarg_0);
il.Emit(OpCodes.Call, Method(disk, "get_Queue"));
il.Emit(Callvirt, check);
il.Append(done);
foreach (var name in new[] { "BeginTrans", "AutoTransaction" })
{
    var operation = Method(engine, name);
    il = operation.Body.GetILProcessor();
    var start = operation.Body.Instructions.First();
    il.InsertBefore(start, Instruction.Create(Ldarg_0));
    il.InsertBefore(start, Instruction.Create(Ldfld, Field(engine, "_disk")));
    il.InsertBefore(start, Instruction.Create(Callvirt, ready));
}

// A preceding flush may fail between MoveToReadable and Run. Rollback still owns
// its writable buffers, but the readable ones are already owned by the queue.
// Keep the original cache assertion for every other discard.
var failed = new MethodDefinition("HasFailed", MethodAttributes.Assembly | MethodAttributes.HideBySig, module.TypeSystem.Boolean);
queue.Methods.Add(failed);
il = failed.Body.GetILProcessor();
il.Emit(Ldarg_0);
il.Emit(Ldfld, log);
il.Emit(Callvirt, Method(writer, "HasFailed"));
il.Emit(Ret);

var dirty = Method(disk, "DiscardDirtyPages");
var discard = Invocation(dirty, "DiscardPage");
var loadCache = discard.Previous.Previous.Previous;
if (loadCache.OpCode != Ldarg_0 || discard.Previous.OpCode != Ldloc_1 || loadCache.Previous.OpCode != Stloc_1)
    throw new InvalidDataException("Unexpected dirty page loop.");
il = dirty.Body.GetILProcessor();
il.InsertBefore(loadCache, Instruction.Create(Ldloc_1));
il.InsertBefore(loadCache, Instruction.Create(Ldfld, shares));
il.InsertBefore(loadCache, Instruction.Create(Ldsfld, Field(module.GetType("LiteDB.Constants"), "BUFFER_WRITABLE")));
il.InsertBefore(loadCache, Instruction.Create(Beq, loadCache));
il.InsertBefore(loadCache, Instruction.Create(Ldarg_0));
il.InsertBefore(loadCache, Instruction.Create(Ldfld, Field(disk, "_queue")));
il.InsertBefore(loadCache, Instruction.Create(Callvirt, Call(Method(disk, "Dispose"), "get_IsValueCreated")));
il.InsertBefore(loadCache, Instruction.Create(Brfalse, loadCache));
il.InsertBefore(loadCache, Instruction.Create(Ldarg_0));
il.InsertBefore(loadCache, Instruction.Create(OpCodes.Call, Method(disk, "get_Queue")));
il.InsertBefore(loadCache, Instruction.Create(Callvirt, failed));
il.InsertBefore(loadCache, Instruction.Create(Brtrue, discard.Next));

// Returning newly allocated pages during rollback uses the same log. If that write
// fails, still dispose the snapshots and release the transaction on this thread.
var transaction = module.GetType("LiteDB.Engine.TransactionService");
var undo = Method(transaction, "Rollback");
var returnPages = Invocation(undo, "ReturnNewPages");
var skip = returnPages.Previous.Previous;
if (skip.Operand != returnPages.Next) throw new InvalidDataException("Unexpected new page branch.");
var leave = Finally(undo, Invocation(undo, "ENSURE").Next, returnPages.Next, undo.Body.Instructions.Last());
skip.Operand = leave; // the empty-page branch also leaves through the finally

foreach (var name in new[] { "Rollback", "AutoTransaction" })
{
    var operation = Method(engine, name);
    var rollback = Invocation(operation, "Rollback");
    var release = Invocation(operation, "ReleaseTransaction");
    var start = rollback.Previous;
    if (name == "AutoTransaction")
    {
        // A checkpoint can fail after CommitAndReleaseTransaction already released the slot.
        // Propagate that error without rolling back or releasing a second time.
        il = operation.Body.GetILProcessor();
        il.InsertBefore(start, Instruction.Create(Ldloc_0));
        il.InsertBefore(start, Instruction.Create(Callvirt, Call(Method(engine, "Rollback"), "get_State")));
        il.InsertBefore(start, Instruction.Create(Brtrue, release.Next)); // Active is zero
    }
    Finally(operation, start, rollback.Next, release.Next, insideCatch: name == "AutoTransaction");
}

engine.Interfaces.Add(new InterfaceImplementation(wait));
var engineWait = AddVoid(engine, "WaitForLog", MethodAttributes.Public | MethodAttributes.Virtual |
    MethodAttributes.NewSlot | MethodAttributes.Final);
// A write inside an explicit transaction may have put no pages on the queue yet.
// Use Commit's lookup without starting, committing or rolling back the caller's transaction.
var commit = Method(engine, "Commit");
var isNew = new VariableDefinition(module.TypeSystem.Boolean);
engineWait.Body.Variables.Add(isNew);
il = engineWait.Body.GetILProcessor();
var committed = Instruction.Create(Ldarg_0);
il.Emit(Ldarg_0);
il.Emit(Ldfld, Field(engine, "_monitor"));
il.Emit(Ldc_I4_0);
il.Emit(Ldc_I4_0);
il.Emit(Ldloca, isNew);
il.Emit(Callvirt, Call(commit, "GetTransaction"));
il.Emit(Brfalse, committed);
il.Emit(Ldc_I4_0);
il.Emit(Ldstr, "Commit the current transaction before waiting for its log.");
il.Emit(Newobj, commit.Body.Instructions.Select(i => i.Operand).OfType<MethodReference>()
    .First(m => m.Name == ".ctor" && m.DeclaringType.Name == "LiteException"));
il.Emit(Throw);
il.Append(committed);
il.Emit(Ldfld, Field(engine, "_disk"));
il.Emit(Callvirt, Method(disk, "get_Queue"));
il.Emit(Callvirt, Method(queue, "Wait"));
il.Emit(Ret);

// A wrapper must explicitly forward the wait. An unsupported engine cannot report success.
var databaseWait = AddVoid(database, "WaitForLog", MethodAttributes.Public);
il = databaseWait.Body.GetILProcessor();
il.Emit(Ldarg_0);
il.Emit(Ldfld, Field(database, "_engine"));
il.Emit(Castclass, wait);
il.Emit(Callvirt, Method(wait, "WaitForLog"));
il.Emit(Ret);

// Checkpoint holds the exclusive transaction lock. A waiting writer already has its
// number, so clearing the WAL index must not issue that number to a later writer.
var clearWal = Method(module.GetType("LiteDB.Engine.WalIndexService"), "Clear");
var reset = clearWal.Body.Instructions.Single(i => i.OpCode == Stfld && i.Operand == Field(clearWal.DeclaringType, "_lastTransactionID"));
il = clearWal.Body.GetILProcessor();
il.Remove(reset.Previous.Previous);
il.Remove(reset.Previous);
il.Remove(reset);

var cache = module.GetType("LiteDB.Engine.MemoryCache");
var getFree = Method(cache, "GetFreePage");
var tryGet = Call(Method(cache, "GetWritablePage"), "TryGetValue");
foreach (var name in new[] { "GetReadablePage", "GetWritablePage" })
    PageReads.Protect(Method(cache, name), Field(cache, "_readable"), tryGet, Call(getFree, "Enter"), Call(getFree, "Exit"));
PageReads.Recycle(Method(cache, "Extend"), Field(cache, "_readable"), shares, tryGet, Call(getFree, "Enter"), Call(getFree, "Exit"));
// A page still in use leaves the map at Clear just like any other. Skip the reset
// and free queue for that buffer. Its outstanding readers keep their own bytes.
var clearCache = Method(cache, "Clear");
il = clearCache.Body.GetILProcessor();
var afterCheck = Invocation(clearCache, "ENSURE").Next;
var startCheck = Invocation(clearCache, "get_PagesInUse").Previous;
while (startCheck != afterCheck)
{
    var next = startCheck.Next;
    il.Remove(startCheck);
    startCheck = next;
}
var resetPage = Invocation(clearCache, "get_Current").Next.Next;
il.InsertBefore(resetPage, Instruction.Create(Ldloc_2));
il.InsertBefore(resetPage, Instruction.Create(Ldfld, shares));
il.InsertBefore(resetPage, Instruction.Create(Brtrue, Invocation(clearCache, "MoveNext").Previous));

Release.Pages(Method(disk, "DiscardDirtyPages"));
Release.Pages(Method(disk, "DiscardCleanPages"));
var snapshot = module.GetType("LiteDB.Engine.Snapshot");
var disposeSnapshot = Method(snapshot, "Dispose");
Release.Snapshot(Method(snapshot, "Clear"), disposeSnapshot);
Release.Rollback(undo);
Release.Transaction(transaction.Methods.Single(m => m.Name == "Dispose" && m.HasParameters), disposeSnapshot,
    Call(Method(transaction, ".ctor"), "get_CurrentManagedThreadId"));
var releaseTransaction = Method(module.GetType("LiteDB.Engine.TransactionMonitor"), "ReleaseTransaction");
Release.Monitor(releaseTransaction);
Release.Finalizer(Method(transaction, "Finalize"));
Opening.Snapshot(Method(snapshot, ".ctor"), disposeSnapshot);
Opening.ReadHeader(Method(snapshot, ".ctor"), Call(getFree, "Enter"), Call(getFree, "Exit"));
Opening.Query(module.GetType("LiteDB.Engine.QueryExecutor"), releaseTransaction);
Allocation.ReadFreeHead(snapshot);
Allocation.Publish(Method(transaction, "Commit"), Call(getFree, "Enter"), Call(getFree, "Exit"));

if (module.AssemblyReferences.Any(a => a.Name == source.Assembly.Name.Name))
    throw new InvalidDataException("The output must not depend on the build utility.");
using var output = File.Open(args[1], FileMode.CreateNew, FileAccess.ReadWrite);
module.Write(output, new WriterParameters { DeterministicMvid = true, Timestamp = 0 });

static MethodDefinition Method(TypeDefinition owner, string name) => owner.Methods.Single(m => m.Name == name);
static FieldDefinition Field(TypeDefinition owner, string name) => owner.Fields.Single(f => f.Name == name);
static MethodReference Call(MethodDefinition method, string name) =>
    method.Body.Instructions.Select(i => i.Operand).OfType<MethodReference>().First(m => m.Name == name);

static Instruction Invocation(MethodDefinition method, string name) =>
    method.Body.Instructions.Single(i => i.Operand is MethodReference called && called.Name == name);

// Keep the shipped cleanup instructions, moving them into a finally around the preceding operation.
static Instruction Finally(MethodDefinition method, Instruction start, Instruction cleanup,
    Instruction after, bool insideCatch = false)
{
    var il = method.Body.GetILProcessor();
    var leave = Instruction.Create(Leave, after);
    il.InsertBefore(cleanup, leave);
    il.InsertBefore(after, Instruction.Create(Endfinally));
    var handlers = method.Body.ExceptionHandlers;
    handlers.Insert(insideCatch ? 0 : handlers.Count, new ExceptionHandler(ExceptionHandlerType.Finally)
    {
        TryStart = start, TryEnd = cleanup, HandlerStart = cleanup, HandlerEnd = after,
    });
    return leave;
}

static ILProcessor Replace(MethodDefinition method)
{
    method.Body = new MethodBody(method) { InitLocals = true };
    return method.Body.GetILProcessor();
}

MethodDefinition AddVoid(TypeDefinition type, string name, MethodAttributes visibility)
{
    var method = new MethodDefinition(name, visibility | MethodAttributes.HideBySig, module.TypeSystem.Void);
    type.Methods.Add(method);
    return method;
}

void Bind(ILProcessor body, MethodDefinition callback, TypeReference type)
{
    var make = new MethodReference(".ctor", module.TypeSystem.Void, type) { HasThis = true };
    make.Parameters.Add(new ParameterDefinition(module.TypeSystem.Object));
    make.Parameters.Add(new ParameterDefinition(module.TypeSystem.IntPtr));
    body.Emit(Ldarg_0);
    body.Emit(Ldftn, callback);
    body.Emit(Newobj, make);
}

// LogWriter has only framework dependencies. Keep its compiled branches, locals and exception handlers.
TypeDefinition Include(string name)
{
    var type = source.GetType(name);
    type.CustomAttributes.Clear();
    if (type.BaseType != null) type.BaseType = module.ImportReference(type.BaseType);
    foreach (var field in type.Fields)
    {
        field.CustomAttributes.Clear();
        field.FieldType = module.ImportReference(field.FieldType);
    }
    foreach (var method in type.Methods)
    {
        method.CustomAttributes.Clear();
        method.ReturnType = module.ImportReference(method.ReturnType);
        foreach (var parameter in method.Parameters)
            parameter.ParameterType = module.ImportReference(parameter.ParameterType);
        if (!method.HasBody) continue;
        foreach (var local in method.Body.Variables)
            local.VariableType = local.VariableType == type ? type : module.ImportReference(local.VariableType);
        foreach (var handler in method.Body.ExceptionHandlers)
            if (handler.CatchType != null) handler.CatchType = module.ImportReference(handler.CatchType);
        foreach (var i in method.Body.Instructions)
        {
            if (i.Operand is MethodReference m && m.DeclaringType != type)
                i.Operand = module.ImportReference(m);
            if (i.Operand is TypeReference t && t != type) i.Operand = module.ImportReference(t);
        }
    }
    source.Types.Remove(type);
    module.Types.Add(type);
    return type;
}
