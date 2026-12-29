using Mono.Cecil;
using Mono.Cecil.Cil;
using static Mono.Cecil.Cil.OpCodes;

internal static class PageReads
{
    // GetFreePage already holds _free for the entire call to Extend. Keep disk reads outside
    // that lock, then take it to confirm the mapping and increment the reader count together.
    internal static void Protect(MethodDefinition read, FieldDefinition free, FieldDefinition readable,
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
        var start = Instruction.Create(Ldarg_0);
        Before(start);
        Before(Instruction.Create(Ldfld, free));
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
        il.Emit(Ldarg_0);
        il.Emit(Ldfld, free);
        il.Emit(OpCodes.Call, exit);
        il.Append(done);
        il.Append(end);
        il.Emit(Ret);
        body.ExceptionHandlers.Add(new ExceptionHandler(ExceptionHandlerType.Finally)
        {
            TryStart = start, TryEnd = release, HandlerStart = release, HandlerEnd = end
        });
    }
}
