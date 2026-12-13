// Copyright (c) Ivan Bondarev, Stanislav Mikhalkovich (for details please see \doc\copyright.txt)
// This code is distributed under the GNU LGPL (for details please see \doc\license.txt)
namespace SyntaxVisitors
{
	public static class AsyncCapturedNamesHelper
	{
		public static string StateFieldName => "<>1__state";
		public static string TcsFieldName => "<>t__tcs";
		public static string ResultFieldName => "<>r__result";
		public static string SelfFieldName => "<>4__self";

		public static string MakeCapturedParameterFieldName(string n) => $"<>3__{n}";
		public static string MakeCapturedLocalFieldName(string n) => $"<>5__{n}";
		public static string MakeAwaiterFieldName(int n) => $"<>u__{n}";
		public static string MakeAwaitTempName(int n) => $"<>w__{n}";
	}
}