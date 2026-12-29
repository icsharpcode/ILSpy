.assembly extern mscorlib
{
	.publickeytoken = ( B7 7A 5C 56 19 34 E0 89 )
	.ver 4:0:0:0
}

.assembly EscapedIdentifierCollision
{
	.ver 1:0:0:0
}

.module EscapedIdentifierCollision.dll

// Two fields whose metadata names only differ in characters the identifier escape
// encodes: 'a b' escapes to "a_0020b", the second field already uses that spelling
// verbatim. Escaping both name-based would declare one field twice and bind every
// reference to the same member, so the escaped spelling has to stay distinguishable.
.class public auto ansi beforefieldinit EscapedIdentifierCollision extends [mscorlib]System.Object
{
	.field public int32 'a b'
	.field public int32 a_0020b

	.method public hidebysig specialname rtspecialname instance void .ctor() cil managed
	{
		.maxstack 8
		ldarg.0
		call instance void [mscorlib]System.Object::.ctor()
		ret
	}

	.method public hidebysig instance int32 GetFirst() cil managed
	{
		.maxstack 8
		ldarg.0
		ldfld int32 EscapedIdentifierCollision::'a b'
		ret
	}

	.method public hidebysig instance int32 GetSecond() cil managed
	{
		.maxstack 8
		ldarg.0
		ldfld int32 EscapedIdentifierCollision::a_0020b
		ret
	}
}
