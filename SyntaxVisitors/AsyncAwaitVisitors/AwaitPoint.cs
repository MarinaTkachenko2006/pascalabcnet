// Copyright (c) Ivan Bondarev, Stanislav Mikhalkovich (for details please see \doc\copyright.txt)
// This code is distributed under the GNU LGPL (for details please see \doc\license.txt)
using PascalABCCompiler.SyntaxTree;

namespace SyntaxVisitors
{
	internal class AwaitPoint
	{
		public int Index;
		public expression ExprToQCE;
		public bool ResultUsed;
		public string LabelName;
		public string TempName;
		public await_expr OriginalNode;
	}
}