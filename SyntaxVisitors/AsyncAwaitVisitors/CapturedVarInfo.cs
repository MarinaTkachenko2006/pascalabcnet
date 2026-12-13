// Copyright (c) Ivan Bondarev, Stanislav Mikhalkovich (for details please see \doc\copyright.txt)
// This code is distributed under the GNU LGPL (for details please see \doc\license.txt)
using PascalABCCompiler.SyntaxTree;

namespace SyntaxVisitors
{
	internal class CapturedVarInfo
	{
		public string OriginalName;
		public string FieldName;
		public type_definition SyntacticType;
		public expression Initializer;
		public bool IsParameter;
		public bool IsResult;
		public bool IsSelf;
	}
}