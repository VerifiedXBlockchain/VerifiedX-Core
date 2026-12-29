using Mono.Cecil;
using Mono.Cecil.Cil;
using static Mono.Cecil.Cil.OpCodes;

// Before a snapshot joins the transaction or a reader reaches the caller,
// a failed open must release what the caller cannot yet dispose.
internal static class Opening
{
    public static void Snapshot(MethodDefinition constructor, MethodDefinition dispose)
    {
        var il = constructor.Body.GetILProcessor();
        // Read snapshots skip EnterLock. The protected region starts at the
        // first common instruction, after any write lock has been acquired.
        var start = constructor.Body.Instructions.Single(i => i.Operand is MethodReference { Name: "EnterLock" }).Next;
        var last = constructor.Body.Instructions.Single(i => i.OpCode == Ret);
        var done = Instruction.Create(Ret);
        last.OpCode = Leave;
        last.Operand = done;
        var cleanup = Instruction.Create(Ldarg_0);
        il.Append(cleanup);
        il.Emit(OpCodes.Call, dispose);
        il.Emit(Endfinally);
        il.Append(done);
        constructor.Body.ExceptionHandlers.Add(new ExceptionHandler(ExceptionHandlerType.Fault)
        {
            TryStart = start, TryEnd = cleanup, HandlerStart = cleanup, HandlerEnd = done
        });
    }

    public static void Query(TypeDefinition executor, MethodDefinition release)
    {
        var method = executor.Methods.Single(m => m.Name == "ExecuteQuery" && m.HasParameters);
        var il = method.Body.GetILProcessor();
        var model = (TypeDefinition)method.Body.Variables.Single().VariableType;
        var transaction = model.Fields.Single(f => f.Name == "transaction");
        var created = model.Fields.Single(f => f.Name == "isNew");
        var monitor = executor.Fields.Single(f => f.Name == "_monitor");
        var cursor = executor.Fields.Single(f => f.Name == "_cursor");
        var calls = method.Body.Instructions;
        var cursors = (MethodReference)calls.Single(i => i.Operand is MethodReference { Name: "get_OpenCursors" }).Operand;
        var remove = model.NestedTypes.SelectMany(t => t.Methods).Where(m => m.HasBody)
            .SelectMany(m => m.Body.Instructions).Select(i => i.Operand).OfType<MethodReference>()
            .First(m => m.Name == "Remove" && m.DeclaringType.FullName == cursors.ReturnType.FullName);

        // BsonDataReader advances the iterator during construction. A failure
        // inside its normal finally may already have removed this cursor.
        // Remove succeeds only if this open still owns the cleanup.
        var start = calls.Single(i => i.Operand is MethodReference { Name: "Add" }).Next;
        var result = new VariableDefinition(method.ReturnType);
        method.Body.Variables.Add(result);
        var last = calls.Single(i => i.OpCode == Ret);
        last.OpCode = Stloc;
        last.Operand = result;
        var done = Instruction.Create(Ldloc, result);
        il.Emit(Leave, done);
        var cleanup = Instruction.Create(Ldloc_0);
        var end = Instruction.Create(Endfinally);
        il.Append(cleanup);
        il.Emit(Ldfld, transaction);
        il.Emit(Callvirt, cursors);
        il.Emit(Ldarg_0);
        il.Emit(Ldfld, cursor);
        il.Emit(Callvirt, remove);
        il.Emit(Brfalse, end);
        il.Emit(Ldloc_0);
        il.Emit(Ldfld, created);
        il.Emit(Brfalse, end);
        il.Emit(Ldarg_0);
        il.Emit(Ldfld, monitor);
        il.Emit(Ldloc_0);
        il.Emit(Ldfld, transaction);
        il.Emit(Callvirt, release);
        il.Append(end);
        il.Append(done);
        il.Emit(Ret);
        method.Body.ExceptionHandlers.Add(new ExceptionHandler(ExceptionHandlerType.Fault)
        {
            TryStart = start, TryEnd = cleanup, HandlerStart = cleanup, HandlerEnd = done
        });
    }
}
