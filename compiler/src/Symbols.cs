namespace Sablec;

// ---------------------------------------------------------------------------
// Symbols produced by semantic binding. The code generator walks these to lay
// out objects, vtables and statics.
// ---------------------------------------------------------------------------

public partial class ClassSymbol
{
    public string Name, QualifiedName, File;
    public ClassSymbol Base;
    public List<ClassSymbol> Interfaces = new();
    public bool IsInterface, IsEnum, IsAbstract, IsSealed, IsStaticClass, IsStruct;
    public string Namespace = "";                      // "" = global namespace
    public List<string> TypeParams;                    // generic type parameters (open generic template)
    public List<FieldSymbol> Fields = new();
    public List<FieldSymbol> StaticFields = new();     // includes consts (const -> IsConst)
    public List<MethodSymbol> Methods = new();         // instance + static
    public List<PropSym> Props = new();
    public int InstanceSize = 16;                      // header + fields
    public int VtSlots = 3;                            // 0 ToString, 1 Equals, 2 GetHashCode
    public int TypeInfoId = -1;                        // index into runtime type table
    public List<EnumConstDecl> EnumConsts;
    public DeclExprEval OrderedInits;                  // null; kept for future use
    public bool IsTaskType;                            // System.Task / System.Task<R> (flag survives monomorphization)

    public bool DerivesFrom(ClassSymbol c) { for (var s = this; s != null; s = s.Base) if (s == c) return true; return false; }
    public bool Implements(ClassSymbol iface) => Interfaces.Contains(iface) || Base != null && Base.Implements(iface);
    public IEnumerable<ClassSymbol> SelfAndBases() { for (var s = this; s != null; s = s.Base) yield return s; }
}

public sealed partial class FieldSymbol
{
    public string Name; public SType Type; public ClassSymbol Owner;
    public bool IsStatic, IsConst, IsReadonly, IsEnumInternal;
    public int Offset = -1;              // instance offset, or static slot index
    public object ConstValue;            // for constants (evaluated literal)
    public bool GeneratedBacking;
    public FieldDecl Decl;
}

public sealed partial class MethodSymbol
{
    public string Name; public string QualifiedName; public ClassSymbol Owner;
    public SType RetType; public List<Param> Params = new();
    public bool IsStatic, IsVirtual, IsOverride, IsAbstract, IsCtor, IsUserOperator, IsSynthesized, IsExtern;
    public List<string> TypeParams;              // generic method type parameters
    public ClassSymbol GenericOrigin;            // owner of the template this method was instantiated from
    public string OpName;                // "+", "-", "==" ... for operators
    public int VtSlot = -1;              // virtual slot (instance virtuals)
    public int Id = -1;                  // global method id (stack traces)
    public MethodDecl Decl;
    public bool IsInterfaceMethod;       // declared in an interface
    public int IfaceSlot = -1;           // slot within declaring interface's table
    public bool IsSealedMethod;
    public bool IsAsync;                 // `async` method: returns Task<R> (auto-wrapped) or acts as void

    public string SigWithTypes()
    {
        var ps = string.Join(", ", Params.Select(p => p.Type.Resolved != null ? p.Type.Resolved.Name : p.Type.Name));
        return $"{Owner.QualifiedName}.{Name}({ps})";
    }
    public int Arity => Params.Count;
    public bool IsGeneric => TypeParams != null && TypeParams.Count > 0;
}

public sealed partial class PropSym
{
    public string Name; public SType Type; public ClassSymbol Owner;
    public bool HasGet, HasSet;
    public MethodSymbol Getter, Setter;
    public bool IsIndexer; public List<Param> IndexParams;
    public FieldSymbol Backing;
}

public sealed partial class LocalSymbol
{
    public string Name; public SType Type; public Span Span;
    public bool IsParam; public int Slot = -1;           // frame slot (assigned per method)
    public bool IsTemp;
    public bool IsRefParam;                              // ref/out parameter: slot holds a POINTER to the storage
    public int FrameSlots = 1;                           // slots occupied (structs > 8 bytes use more)
}

// Marker for initializer evaluation strategies (not used in v1 codegen).
public sealed class DeclExprEval { }
