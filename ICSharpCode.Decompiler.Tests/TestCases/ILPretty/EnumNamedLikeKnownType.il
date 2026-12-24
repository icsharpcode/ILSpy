.assembly extern mscorlib
{
	.publickeytoken = ( B7 7A 5C 56 19 34 E0 89 )
	.ver 4:0:0:0
}
.assembly EnumNamedLikeKnownType
{
	.ver 1:0:0:0
}
.module EnumNamedLikeKnownType.dll

// Each enum name matches its underlying primitive type's known System type name.
.class public auto ansi sealed System.String
	extends [mscorlib]System.Enum
{
	.field public specialname rtspecialname string value__
}

.class public auto ansi sealed System.Int32
	extends [mscorlib]System.Enum
{
	.field public specialname rtspecialname int32 value__
}

// Each enum name matches the other enum's underlying primitive type.
.class public auto ansi sealed System.Int16
	extends [mscorlib]System.Enum
{
	.field public specialname rtspecialname int64 value__
}

.class public auto ansi sealed System.Int64
	extends [mscorlib]System.Enum
{
	.field public specialname rtspecialname int16 value__
}

// An ordinary enum whose underlying primitive type has a same-named type in this module.
.class public auto ansi sealed OrdinaryEnum
	extends [mscorlib]System.Enum
{
	.field public specialname rtspecialname int32 value__
	.field public static literal valuetype OrdinaryEnum A = int32(0x00000000)
	.field public static literal valuetype OrdinaryEnum B = int32(0x00000001)
}
