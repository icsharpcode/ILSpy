using System;
using System.Runtime.CompilerServices;

public class VBDelegateCache
{
	public Action MakeAction()
	{
#pragma warning disable IDE0055
		return [SpecialName] () => {
			Console.WriteLine("fixed");
		};
#pragma warning restore IDE0055
	}
}
