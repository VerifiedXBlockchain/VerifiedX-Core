using Mono.Cecil;
using Mono.Cecil.Cil;
using static Mono.Cecil.Cil.OpCodes;

internal static class PageReads
{
    // Keep stream reads outside the page lock. Then confirm the mapping and increment
    // the reader count while Extend cannot recycle that particular buffer.
    internal static void Protect(MethodDefinition read, FieldDefinition readable,
        MethodReference tryGet, MethodReference enter, MethodReference exit)
    {
        var body = read.Body;
        var il = body.GetILProcessor();
        var page = new VariableDefinition(read.ReturnType);
        var current = new VariableDefinition(read.ReturnType);
        var taken = new VariableDefinition(read.Module.TypeSystem.Boolean);
        body.Variables.Add(page);
        body.Variables.Add(current);
        body.Variables.Add(taken);

        // Local 1 is the key. Keep GetOrAdd and its factory, the timestamp and Interlocked.Increment.
        var retry = body.Instructions.Single(i => i.OpCode == Stloc_1).Next;
        var timestamp = body.Instructions.Single(i => i.Operand is MethodReference { Name: "GetOrAdd" }).Next;
        void Before(Instruction instruction) => il.InsertBefore(timestamp, instruction);
        Before(Instruction.Create(Stloc, page));
        Before(Instruction.Create(Ldc_I4_0));
        Before(Instruction.Create(Stloc, taken));
        var start = Instruction.Create(Ldloc, page);
        Before(start);
        Before(Instruction.Create(Ldloca, taken));
        Before(Instruction.Create(OpCodes.Call, enter));
        Before(Instruction.Create(Ldarg_0));
        Before(Instruction.Create(Ldfld, readable));
        Before(Instruction.Create(Ldloc_1));
        Before(Instruction.Create(Ldloca, current));
        Before(Instruction.Create(Callvirt, tryGet));
        var again = Instruction.Create(Leave, retry);
        Before(Instruction.Create(Brfalse, again));
        Before(Instruction.Create(Ldloc, current));
        Before(Instruction.Create(Ldloc, page));
        var same = Instruction.Create(Ldloc, page);
        Before(Instruction.Create(Beq, same));
        Before(again);
        Before(same);

        var end = Instruction.Create(Ldloc, page);
        il.Replace(body.Instructions.Single(i => i.OpCode == Ret), Instruction.Create(Pop));
        il.Emit(Leave, end);
        var release = Instruction.Create(Ldloc, taken);
        il.Append(release);
        var done = Instruction.Create(Endfinally);
        il.Emit(Brfalse, done);
        il.Emit(Ldloc, page);
        il.Emit(OpCodes.Call, exit);
        il.Append(done);
        il.Append(end);
        il.Emit(Ret);
        body.ExceptionHandlers.Add(new ExceptionHandler(ExceptionHandlerType.Finally)
        {
            TryStart = start, TryEnd = release, HandlerStart = release, HandlerEnd = end
        });
    }

    // Extend already holds the free queue lock against other extensions. Look up each
    // candidate before removing it. Under its own lock skip any page a reader has taken.
    internal static void Recycle(MethodDefinition extend, FieldDefinition readable, FieldDefinition shares,
        MethodReference tryGet, MethodReference enter, MethodReference exit)
    {
        var body = extend.Body;
        var il = body.GetILProcessor();
        var page = new VariableDefinition(shares.DeclaringType);
        body.Variables.Add(page);
        var taken = new VariableDefinition(extend.Module.TypeSystem.Boolean);
        body.Variables.Add(taken);
        var remove = body.Instructions.Single(i => i.Operand is MethodReference { Name: "TryRemove" });
        var begin = body.Instructions.Single(i => i.OpCode == Stloc_3).Next;
        var end = body.Instructions.First(i => i.Operand is MethodReference { Name: "Enqueue" }).Next;
        // Replace the attempt to put an in-use page back. No other extension can
        // replace this entry while the free queue is locked.
        var reset = body.Instructions.Single(i => i.Operand is FieldReference { Name: "Position" }).Previous.Previous;
        var old = remove.Next.Next.Next;
        while (old != reset)
        {
            var next = old.Next;
            il.Remove(old);
            old = next;
        }
        foreach (var i in body.Instructions.Where(i => i.OpCode == Br_S)) i.OpCode = Br;
        void Put(Instruction instruction) => il.InsertBefore(begin, instruction);
        Put(Instruction.Create(Ldarg_0));
        Put(Instruction.Create(Ldfld, readable));
        Put(Instruction.Create(Ldloc_3));
        Put(Instruction.Create(Ldloca, page));
        Put(Instruction.Create(Callvirt, tryGet));
        Put(Instruction.Create(Brfalse, end));
        Put(Instruction.Create(Ldc_I4_0));
        Put(Instruction.Create(Stloc, taken));
        var start = Instruction.Create(Ldloc, page);
        Put(start);
        Put(Instruction.Create(Ldloca, taken));
        Put(Instruction.Create(OpCodes.Call, enter));
        Put(Instruction.Create(Ldloc, page));
        Put(Instruction.Create(Ldfld, shares));
        Put(Instruction.Create(Brfalse, begin));
        Put(Instruction.Create(Leave, end));

        var release = Instruction.Create(Ldloc, taken);
        var done = Instruction.Create(Endfinally);
        il.InsertBefore(end, Instruction.Create(Leave, end));
        il.InsertBefore(end, release);
        il.InsertBefore(end, Instruction.Create(Brfalse, done));
        il.InsertBefore(end, Instruction.Create(Ldloc, page));
        il.InsertBefore(end, Instruction.Create(OpCodes.Call, exit));
        il.InsertBefore(end, done);
        body.ExceptionHandlers.Add(new ExceptionHandler(ExceptionHandlerType.Finally)
        {
            TryStart = start, TryEnd = release, HandlerStart = release, HandlerEnd = end
        });
    }
}
