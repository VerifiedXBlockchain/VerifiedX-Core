using Mono.Cecil;
using Mono.Cecil.Cil;
using static Mono.Cecil.Cil.OpCodes;

// Keep the first cleanup error on the stack frame of the operation that must finish.
// This leaves successful release paths allocation-free, including individual page releases.
internal sealed class Release
{
    private readonly MethodBody _body;
    private readonly ILProcessor _il;
    private readonly VariableDefinition _first;
    private readonly VariableDefinition _error;

    private Release(MethodDefinition method)
    {
        _body = method.Body;
        _body.InitLocals = true;
        _il = _body.GetILProcessor();
        var module = method.Module;
        var type = new TypeReference("System", "Exception", module, module.TypeSystem.CoreLibrary);
        _body.Variables.Add(_first = new VariableDefinition(type));
        _body.Variables.Add(_error = new VariableDefinition(type));
        // Inserting handlers lengthens the loop branches in Dispose.
        foreach (var i in _body.Instructions)
        {
            if (i.OpCode == Br_S) i.OpCode = Br;
            if (i.OpCode == Brtrue_S) i.OpCode = Brtrue;
            if (i.OpCode == Brfalse_S) i.OpCode = Brfalse;
            if (i.OpCode == Bne_Un_S) i.OpCode = Bne_Un;
            if (i.OpCode == Leave_S) i.OpCode = Leave;
        }
    }

    private Instruction Calls(string name) =>
        _body.Instructions.Single(i => i.Operand is MethodReference m && m.Name == name);

    // The original instructions from start through last have empty stack at both ends.
    private void Guard(Instruction start, Instruction last)
    {
        var after = last.Next;
        var resume = Instruction.Create(Nop);
        var leave = Instruction.Create(Leave, resume);
        // The conditional skip in each of the disk's two discard loops now leaves the try.
        for (var i = start; i != after; i = i.Next)
            if (i.Operand == after) i.Operand = leave;

        var handler = Instruction.Create(Stloc, _error);
        var done = Instruction.Create(Leave, resume);
        void Put(Instruction instruction) => _il.InsertBefore(after, instruction);
        Put(leave);
        Put(handler);
        Put(Instruction.Create(Ldloc, _first));
        Put(Instruction.Create(Brtrue, done));
        Put(Instruction.Create(Ldloc, _error));
        Put(Instruction.Create(Stloc, _first));
        Put(done);
        Put(resume);
        _body.ExceptionHandlers.Insert(0, new ExceptionHandler(ExceptionHandlerType.Catch)
        {
            CatchType = _first.VariableType, TryStart = start, TryEnd = handler, HandlerStart = handler, HandlerEnd = resume,
        });
    }

    private void Finish()
    {
        // Keep branches to the old return, including ReleaseTransaction's query-only path.
        _body.Instructions.Last().OpCode = Ldloc;
        _body.Instructions.Last().Operand = _first;
        var done = Instruction.Create(Ret);
        _il.Emit(Brfalse, done);
        _il.Emit(Ldloc, _first);
        var module = _body.Method.Module;
        var dispatch = new TypeReference("System.Runtime.ExceptionServices", "ExceptionDispatchInfo", module, module.TypeSystem.CoreLibrary);
        var report = new MethodReference("Throw", module.TypeSystem.Void, dispatch);
        report.Parameters.Add(new ParameterDefinition(_first.VariableType));
        _il.Emit(OpCodes.Call, report);
        _il.Append(done);
    }

    public static void Pages(MethodDefinition discard)
    {
        var pages = new Release(discard);
        pages.Guard(pages.Calls("get_Current").Next.Next, pages.Calls("DiscardPage"));
        pages.Finish();
    }

    private void DiscardBatches()
    {
        foreach (var name in new[] { "DiscardDirtyPages", "DiscardCleanPages" })
        {
            var discard = Calls(name);
            var start = discard;
            while (start.OpCode != Ldarg_0) start = start.Previous;
            Guard(start, discard);
        }
    }

    public static void Snapshot(MethodDefinition clear, MethodDefinition dispose)
    {
        // Clear releases each local read. Dispose still owes the collection page even
        // if one of those releases failed. Keep the first failure across both steps.
        var local = new Release(clear);
        local.Guard(local.Calls("get_Current").Previous, local.Calls("Release"));
        local.Finish();
        var snapshot = new Release(dispose);
        snapshot.Guard(dispose.Body.Instructions.First(), snapshot.Calls("Clear"));
        var collection = snapshot.Calls("Release");
        snapshot.Guard(collection.Previous.Previous.Previous, collection);
        snapshot.Finish();
    }

    public static void Rollback(MethodDefinition rollback)
    {
        // The existing finally must reach Aborted. Otherwise releasing the transaction
        // repeats the dirty batch and can replace the original error.
        var tx = new Release(rollback);
        tx.DiscardBatches();
        var close = rollback.Body.Instructions.Single(i => i.Operand is MethodReference { Name: "Dispose", DeclaringType.Name: "Snapshot" });
        tx.Guard(close.Previous, close);
        tx.Finish();
    }

    public static void Transaction(MethodDefinition dispose, MethodDefinition disposeSnapshot, MethodReference currentThread)
    {
        var tx = new Release(dispose);
        var body = dispose.Body;
        // An active transaction released directly still owns its collection locks.
        // Close each write snapshot after both batches, just as Rollback does.
        var next = tx.Calls("DiscardCleanPages").Next;
        tx.DiscardBatches();
        // Engine shutdown can dispose transactions owned by another thread. Only the
        // owning thread can exit a collection monitor. Still discard the buffers above.
        tx._il.InsertBefore(next, Instruction.Create(Ldarg_0));
        tx._il.InsertBefore(next, Instruction.Create(Ldfld, dispose.DeclaringType.Fields.Single(f => f.Name == "_threadID")));
        tx._il.InsertBefore(next, Instruction.Create(OpCodes.Call, currentThread));
        tx._il.InsertBefore(next, Instruction.Create(Bne_Un, next));
        var write = Instruction.Create(Ldloc_1);
        var close = Instruction.Create(Callvirt, disposeSnapshot);
        tx._il.InsertBefore(next, write);
        tx._il.InsertBefore(next, close);
        tx.Guard(write, close);
        // Each buffer, including the collection page, has its own release.
        foreach (var call in body.Instructions.Where(i => i.Operand is MethodReference { Name: "Release" }).ToArray())
        {
            var page = new VariableDefinition(((MethodReference)call.Operand).DeclaringType);
            body.Variables.Add(page);
            tx._il.InsertBefore(call, Instruction.Create(Stloc, page));
            var start = Instruction.Create(Ldloc, page);
            tx._il.InsertBefore(call, start);
            tx.Guard(start, call);
        }
        var reader = body.Instructions.Single(i => i.Operand is MethodReference { Name: "Dispose", DeclaringType.Name: "DiskReader" });
        tx.Guard(reader.Previous.Previous, reader);
        tx.Finish();
    }

    public static void Monitor(MethodDefinition release)
    {
        var monitor = new Release(release);
        monitor.Guard(release.Body.Instructions.First(), monitor.Calls("Dispose"));
        monitor.Finish();
    }

    public static void Finalizer(MethodDefinition finalize)
    {
        // Preserve the base finalizer in its existing finally. No caller can receive a
        // finalizer exception, including a failure to detach an already closed monitor.
        var finalizer = new Release(finalize);
        finalizer.Guard(finalize.Body.Instructions.First(), finalizer.Calls("Dispose"));
    }
}
