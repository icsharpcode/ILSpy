using System;
using System.Runtime.CompilerServices;

public class VBDelegateCache
{
	public Action MakeAction()
	{
#pragma warning disable format
		return [SpecialName] () => {
			Console.WriteLine("fixed");
		};
#pragma warning restore format
	}
}
