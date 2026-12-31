namespace Sablec;

// ---------------------------------------------------------------------------
// AST. Expression and statement nodes carry binding results added by the
// analyzer (bound type, resolved target) which the code generator consumes.
// ---------------------------------------------------------------------------

public enum Prim { Int, Long, Bool, Double, Char, String, Object, Void }

// -------- Types (post-binding) --------
public abstract class SType
{
    public abstract string Name { get; }
    public abstract bool IsNumeric { get; }
    public abstract bool IsRef { get; }          // heap reference (may be null)
    public virtual bool IsPrim => false;
    public virtual int Size => 8;                // element size for arrays
}

public sealed class PrimType : SType
{
    public Prim Kind;
    public PrimType(Prim k) { Kind = k; }
    public override string Name => Kind switch { Prim.Int => "int", Prim.Long => "long", Prim.Bool => "bool",
        Prim.Double => "double", Prim.Char => "char", Prim.String => "string", Prim.Object => "object", _ => "void" };
    public override bool IsNumeric => Kind == Prim.Int || Kind == Prim.Long || Kind == Prim.Double || Kind == Prim.Char;
    public override bool IsRef => Kind == Prim.String || Kind == Prim.Object;
    public override bool IsPrim => Kind != Prim.Void;
    public override int Size => Kind == Prim.Int || Kind == Prim.Char ? (Kind == Prim.Char ? 2 : 4)
                             : Kind == Prim.Bool ? 1 : 8;
}

public sealed class ClassType : SType
{
    public ClassSymbol Sym;
    public ClassType(ClassSymbol s) { Sym = s; }
    public override string Name => Sym.QualifiedName;
    public override bool IsNumeric => false;
    public override bool IsRef => true;
    public override int Size => 8;
}

public sealed class ArrayType : SType
{
    public SType Elem;
    public ArrayType(SType e) { Elem = e; }
    public override string Name => Elem.Name + "[]";
    public override bool IsNumeric => false;
    public override bool IsRef => true;
    public override int Size => 8;
}

public sealed class ErrorType : SType
{
    public static readonly ErrorType Inst = new ErrorType();
    public override string Name => "<error>"; public override bool IsNumeric => false; public override bool IsRef => false;
}

// -------- Modifiers --------
[Flags]
public enum Mods { None = 0, Public = 1, Private = 2, Static = 4, Virtual = 8, Override = 16, Abstract = 32,
                   Sealed = 64, Readonly = 128, Const = 256, Extern = 512, Async = 1024 }

// -------- Program --------
public sealed class Compilation
{
    public List<ClassDecl> Classes = new();
    public Dictionary<string, string> Sources;   // file -> text, for diagnostics
    public List<string> Files = new();
    public List<string> Usings = new();          // using directives of the current unit
    public Dictionary<string, List<string>> UsingsByFile = new();   // file -> using directives
    public List<Stmt> TopLevelStmts;             // script mode: statements before any type decl
    public string ScriptFile;                    // the file the top-level statements came from
    public Span ScriptSpan;                      // span of the first top-level statement
}

public abstract class MemberDecl
{
    public Span Span; public List<string> Modifiers; public Mods Mods;

    public bool Has(Mods m) => (Mods & m) != 0;
    public bool IsPublic => (Mods & Mods.Private) == 0;   // default public
}

public sealed class ClassDecl : MemberDecl
{
    public string Name; public string BaseName; public List<string> InterfaceNames = new();
    public List<string> Names = new();                    // ordered member names for stable layout
    public List<FieldDecl> Fields = new();
    public List<MethodDecl> Methods = new();
    public List<PropertyDecl> Properties = new();
    public List<CtorDecl> Ctors = new();
    public List<OperatorDecl> Operators = new();
    public List<EnumConstDecl> EnumConsts = new();        // enums only
    public bool IsInterface, IsEnum, IsStaticClass, IsStruct;
    public string File;
    public string Namespace = "";                         // "" = global namespace
    public List<string> TypeParams;                       // generic type parameters (T, K, V...)

    // filled by analyzer
    public ClassSymbol Sym;
}

public partial class EnumConstDecl : MemberDecl
{
    public string Name; public List<Expr> Args; public List<MethodDecl> Body; // per-constant overrides
    public FieldSymbol Sym; public ClassSymbol ConstantClass;                 // synthesized class per constant
}

public sealed class FieldDecl : MemberDecl
{
    public string Name; public TypeRef Type; public Expr Init;               // Init for static/const/field initializers
    public FieldSymbol Sym;
}

public partial class MethodDecl : MemberDecl
{
    public string Name; public TypeRef RetType; public List<Param> Params = new();
    public Block Body; public Expr ExprBody;                                 // => expr
    public bool IsCtor, IsDtor;
    public TypeRef BaseCall; public List<Expr> BaseArgs;                     // ctor : base(args)
    public List<string> TypeParams;                                          // generic method <T, U>
    public MethodSymbol Sym;
}

public sealed class CtorDecl : MethodDecl { }

public sealed class Param
{
    public string Name; public TypeRef Type; public Span Span;
    public LocalSymbol Sym;
    public int RefKind;                                   // 0 = value, 1 = ref, 2 = out
}

public sealed partial class PropertyDecl : MemberDecl
{
    public string Name; public TypeRef Type;
    public Block GetBody, SetBody; public Expr GetExpr;                      // full accessors or expression-bodied get
    public bool HasGet, HasSet, AutoGet, AutoSet;
    public Expr AutoInit;
    public IndexerDecl AsIndexer;                                            // non-null for indexers
    public PropSym Sym;
}

public sealed class IndexerDecl { public List<Param> Params = new(); }

public sealed partial class OperatorDecl : MethodDecl { public string OpName; }

// -------- Types (source-level) --------
public sealed class TypeRef
{
    public string Name; public int ArrayDepth; public Span Span;
    public List<TypeRef> TypeArgs;                        // non-null for generic types: List<int>
    public static readonly TypeRef Var = new TypeRef { Name = "var" };
    public SType Resolved;
    public bool IsGeneric => TypeArgs != null;
}

// -------- Statements --------
public abstract class Stmt { public Span Span; }

public sealed class Block : Stmt { public List<Stmt> Stmts = new(); }

public sealed class VarStmt : Stmt
{
    public List<(string name, Span span, Expr init)> Vars = new();
    public TypeRef DeclType;                                                 // null for `var`
    public List<LocalSymbol> Syms;
}

public sealed class ExprStmt : Stmt { public Expr Expr; }

public sealed class IfStmt : Stmt { public Expr Cond; public Stmt Then, Else; }

public sealed class WhileStmt : Stmt { public Expr Cond; public Stmt Body; }
public sealed class DoWhileStmt : Stmt { public Expr Cond; public Stmt Body; }
public sealed class ForStmt : Stmt { public Stmt Init; public Expr Cond; public Expr Step; public Stmt Body; }
public partial class ForeachStmt : Stmt
{
    public string VarName; public TypeRef VarType; public Expr Sequence; public Stmt Body;
    public LocalSymbol VarSym; public LocalSymbol HiddenIdx, HiddenLen, HiddenEnum;
    public int EnumKind;                                                     // 0=iface,1=array,2=string
}

public sealed class ReturnStmt : Stmt { public Expr Value; }
public sealed class BreakStmt : Stmt { }
public sealed class ContinueStmt : Stmt { }
public sealed class ThrowStmt : Stmt { public Expr Value; public bool Rethrow; }
public sealed class TryStmt : Stmt
{
    public Block Body; public List<CatchClause> Catches = new(); public Block Finally;
}
public sealed class CatchClause { public string VarName; public TypeRef Type; public Block Body; public LocalSymbol VarSym; public ClassType CatchType; }

public sealed class SwitchStmt : Stmt
{
    public Expr Subject;
    public List<(List<Expr> Cases, Block Body)> Sections = new();            // stacked labels share a body
    public bool HasDefault;
}

// -------- Expressions --------
public abstract class Expr
{
    public Span Span;
    public SType Type;                    // bound type
    public bool IsLValue;                 // assignable (local/field/array elem/prop setter)
    // LValue classification (for loads/stores):
    public LocalSymbol Lcl; public FieldSymbol Fld; public PropSym Prop;
    public bool PropGet, PropSet;
    // Namespace path being walked in a dotted expression (`App.Inner.Q.V`):
    // while non-null the expression is a partially-qualified namespace, not a value.
    public string NsPath;
    // lambda bodies: this node implicitly referenced the ENCLOSING class's
    // `this` and must be rewritten to a captured-this field access
    public bool EnclosingThis;
}

public sealed class LitExpr : Expr
{
    public long IntVal; public double DblVal; public bool BoolVal; public char CharVal;
    public string StrVal; public int LitKind;                                // 0 int,1 long,2 double,3 bool,4 char,5 string,6 null
}

public sealed partial class NameExpr : Expr { public string Name; public bool IsType; public ClassType TypeRefType; }
public sealed partial class ParenExpr : Expr { public Expr Inner; }
public sealed partial class ThisExpr : Expr { }
public sealed partial class BaseAccessExpr : Expr { public string Member; public bool IsMethod; public List<Expr> CallArgs; public MethodSymbol Method; }
public sealed partial class MemberExpr : Expr { public Expr Target; public string Name; public bool Call; public List<Expr> CallArgs; public MethodSymbol Method; public FieldSymbol Field; public PropSym PropAccess; public bool IsLengthProp; public bool IsTypeAccess; public ClassSymbol TargetClass; }
public sealed partial class IndexExpr : Expr { public Expr Target, Index; }
public sealed partial class NewExpr : Expr { public string TypeName; public int ArrayDepth; public List<Expr> Args; public Expr ArraySize; public List<Expr> ArrayInit; public TypeRef ResolvedRef; public ClassSymbol CtorOwner; public MethodSymbol Ctor; }
public sealed partial class CastExpr : Expr { public Expr Inner; public bool IsCast; }          // (T)expr
public sealed partial class IsExpr : Expr { public Expr Inner; public ClassType TestType; public bool IsNullTest; }
public sealed partial class AsExpr : Expr { public Expr Inner; public ClassType AsType; }
public sealed class UnaryExpr : Expr { public string Op; public Expr Operand; public MethodSymbol UserOp; }
public sealed class IncDecExpr : Expr { public string Op; public Expr Operand; public bool Prefix; }
public partial class BinaryExpr : Expr { public string Op; public Expr Left, Right; public MethodSymbol UserOp; }
public sealed class LogicalExpr : Expr { public bool IsAnd; public Expr Left, Right; }
public partial class AssignExpr : Expr { public Expr Target, Value; public string CompoundOp; }
public sealed class TernaryExpr : Expr { public Expr Cond, Then, Else; }
public sealed class InterpExpr : Expr { public List<(string text, Expr hole)> Parts; public bool WasSingleHole; }

// Lambda / closure: `(x, y) => expr` or `(int x) => { ... }`. The analyzer
// synthesizes a closure class (deriving from System.Func<...>) whose Invoke
// override holds the body; captured locals become closure fields.
public sealed partial class LambdaExpr : Expr
{
    public List<Param> Params = new();
    public Block Body; public Expr ExprBody;              // one of the two
    // filled by the analyzer:
    public ClassSymbol ClosureSym;                        // synthesized closure class
    public MethodSymbol InvokeMethod;                     // its Invoke override
    public List<(LocalSymbol local, FieldSymbol field)> Captures = new();
    public List<FieldSymbol> TransitiveFields = new();    // captures fed from the PARENT closure (same order as Captures; null entry = direct)
    public LambdaExpr ParentLambda;                       // enclosing lambda, if nested
    public bool CaptureThis;                              // body references this
    public bool ThisFromParent;                           // true: ThisField is filled from the parent closure's ThisField
    public FieldSymbol ThisField;
}

// `await taskExpr` — lowered by the analyzer to Wait() + Result access.
public sealed partial class AwaitExpr : Expr { public Expr Inner; }
