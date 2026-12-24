#if EXPECTED_OUTPUT
using System.Runtime.InteropServices;

public enum OrdinaryEnum
{
	A,
	B
}

namespace System
{
	[StructLayout(LayoutKind.Auto)]
	public struct Int16 : Enum
	{
		public long value__;
	}

	[StructLayout(LayoutKind.Auto)]
	public struct Int32 : Enum
	{
		public int value__;
	}

	[StructLayout(LayoutKind.Auto)]
	public struct Int64 : Enum
	{
		public short value__;
	}

	[StructLayout(LayoutKind.Auto)]
	public struct String : Enum
	{
		public string value__;
	}
}
#endif
