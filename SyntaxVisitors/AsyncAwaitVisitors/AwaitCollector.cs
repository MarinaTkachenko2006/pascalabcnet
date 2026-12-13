using System.Collections.Generic;
using PascalABCCompiler.SyntaxTree;

namespace SyntaxVisitors
{
	internal class AwaitCollector : BaseChangeVisitor
	{
		public readonly List<AwaitPoint> Points = new List<AwaitPoint>();

		public override void visit(expression_as_statement eas)
		{
			if (eas.expr is await_expr aw)
			{
				base.visit(aw._subnode);
				AddPoint(aw, resultUsed: false);
				return;
			}
			base.visit(eas);
		}

		public override void visit(await_expr aw)
		{
			base.visit(aw._subnode);
			AddPoint(aw, resultUsed: true);
		}

		private void AddPoint(await_expr aw, bool resultUsed)
		{
			var idx = Points.Count;
			Points.Add(new AwaitPoint
			{
				Index = idx,
				ExprToQCE = aw._subnode,
				ResultUsed = resultUsed,
				LabelName = "lbstate_" + (idx + 1),
				TempName = AsyncCapturedNamesHelper.MakeAwaitTempName(idx),
				OriginalNode = aw,
			});
			System.IO.File.AppendAllText(@"C:\temp\async_log.txt",
				$"[AwaitCollector] added point: idx={idx}, label=lbstate_{idx + 1}, used={resultUsed}, " +
				$"expr={aw._subnode?.GetType().Name}\n");
		}
	}
}