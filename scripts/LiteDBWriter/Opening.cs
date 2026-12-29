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

    // Read the version and the collection ID from the same publication.
    // A writer already holds the collection lock. GetPage and Add run after
    // the header is released, still inside the constructor's failure cleanup.
    public static void ReadHeader(MethodDefinition constructor, MethodReference enter, MethodReference exit)
    {
        var body = constructor.Body;
        var open = body.Instructions.Single(i => i.Operand is MethodDefinition { Name: "Get", DeclaringType.Name: "CollectionService" });
        var get = (MethodDefinition)open.Operand;
        var lookup = get.Body.Instructions.Single(i => i.Operand is MethodReference { Name: "GetCollectionPageID" });
        var page = new ParameterDefinition("pageID", ParameterAttributes.None, constructor.Module.TypeSystem.UInt32);
        get.Parameters.Add(page);
        var service = get.Body.GetILProcessor();
        // The only caller now provides the ID. Keep the existing missing-page
        // check, page read and creation path in CollectionService.Get.
        var find = (MethodReference)lookup.Operand;
        while (get.Body.Instructions[0] != lookup) service.Remove(get.Body.Instructions[0]);
        service.Replace(lookup, Instruction.Create(Ldarg, page));

        var held = new VariableDefinition(constructor.Module.TypeSystem.Boolean);
        var id = new VariableDefinition(page.ParameterType);
        body.Variables.Add(held);
        body.Variables.Add(id);
        body.InitLocals = true;
        var fields = constructor.DeclaringType.Fields;
        var header = fields.Single(f => f.Name == "_header");
        var name = fields.Single(f => f.Name == "_collectionName");
        var first = body.ExceptionHandlers.Single(h => h.HandlerType == ExceptionHandlerType.Fault).TryStart;
        var after = body.Instructions.Single(i => i.OpCode == Stfld && i.Operand is FieldReference { Name: "_readVersion" }).Next;
        if (first.OpCode != Ldarg_0) throw new InvalidDataException("Expected the snapshot version read.");
        var il = body.GetILProcessor();
        // Both the jump for readers and the outer fault handler start at first.
        var next = first.Next;
        il.InsertBefore(next, Instruction.Create(Ldfld, header));
        il.InsertBefore(next, Instruction.Create(Ldloca, held));
        il.InsertBefore(next, Instruction.Create(OpCodes.Call, enter));
        il.InsertBefore(next, Instruction.Create(Ldarg_0));
        il.InsertBefore(after, Instruction.Create(Ldarg_0));
        il.InsertBefore(after, Instruction.Create(Ldfld, header));
        il.InsertBefore(after, Instruction.Create(Ldarg_0));
        il.InsertBefore(after, Instruction.Create(Ldfld, name));
        il.InsertBefore(after, Instruction.Create(Callvirt, find));
        il.InsertBefore(after, Instruction.Create(Stloc, id));
        il.InsertBefore(after, Instruction.Create(Leave, after));
        var cleanup = Instruction.Create(Ldloc, held);
        var end = Instruction.Create(Endfinally);
        il.InsertBefore(after, cleanup);
        il.InsertBefore(after, Instruction.Create(Brfalse, end));
        il.InsertBefore(after, Instruction.Create(Ldarg_0));
        il.InsertBefore(after, Instruction.Create(Ldfld, header));
        il.InsertBefore(after, Instruction.Create(OpCodes.Call, exit));
        il.InsertBefore(after, end);
        body.ExceptionHandlers.Insert(0, new ExceptionHandler(ExceptionHandlerType.Finally)
        {
            TryStart = first, TryEnd = cleanup, HandlerStart = cleanup, HandlerEnd = after
        });
        il.InsertBefore(open, Instruction.Create(Ldloc, id));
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
