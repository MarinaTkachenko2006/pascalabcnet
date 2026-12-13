// Copyright (c) Ivan Bondarev, Stanislav Mikhalkovich (for details please see \doc\copyright.txt)
// This code is distributed under the GNU LGPL (for details please see \doc\license.txt)
using System.Collections.Generic;
using PascalABCCompiler.CoreUtils;
using PascalABCCompiler.SyntaxTree;

namespace SyntaxVisitors
{
	internal class AwaitLoweringVisitor : BaseChangeVisitor
	{
		private readonly GeneratedNamesManager gen;

		public readonly List<ident> AllLabels = new List<ident>();

		private int ifCounter = 0;
		private int whileCounter = 0;
		private int repeatCounter = 0;
		private int forCounter = 0;
		private int foreachCounter = 0;

		private static void Log(string s)
		{
			System.IO.File.AppendAllText(@"C:\temp\async_log.txt", s + "\n");
		}

		public AwaitLoweringVisitor(GeneratedNamesManager gen) { this.gen = gen; }

		public override void visit(if_node ifn)
		{
			var contains = ContainsAwait(ifn);
			Log($"[Lowering] visit(if_node): containsAwait={contains}");
			if (!contains) { base.visit(ifn); return; }
			LowerIf(ifn);
		}

		public override void visit(while_node wn)
		{
			var contains = ContainsAwait(wn);
			Log($"[Lowering] visit(while_node): containsAwait={contains}");
			if (!contains) { base.visit(wn); return; }
			LowerWhile(wn);
		}

		public override void visit(repeat_node rn)
		{
			var contains = ContainsAwait(rn);
			Log($"[Lowering] visit(repeat_node): containsAwait={contains}");
			if (!contains) { base.visit(rn); return; }
			LowerRepeat(rn);
		}

		public override void visit(for_node fn)
		{
			var contains = ContainsAwait(fn);
			Log($"[Lowering] visit(for_node): containsAwait={contains}");
			if (!contains) { base.visit(fn); return; }
			LowerFor(fn);
		}

		public override void visit(foreach_stmt fes)
		{
			var contains = ContainsAwait(fes);
			Log($"[Lowering] visit(foreach_stmt): containsAwait={contains}");
			if (!contains) { base.visit(fes); return; }
			LowerForeach(fes);
		}

		public override void visit(case_node csn)
		{
			var contains = ContainsAwait(csn);
			Log($"[Lowering] visit(case_node): containsAwait={contains}");
			if (!contains) { base.visit(csn); return; }
			LowerCase(csn);
		}

		private void LowerIf(if_node ifn)
		{
			var n = ifCounter++;
			Log($"[Lowering] LowerIf: ifCounter={n}");
			var lbElse = new ident("lbif_else_" + n, ifn.source_context);
			var lbAfter = new ident("lbif_after_" + n, ifn.source_context);
			AllLabels.Add(lbElse);
			AllLabels.Add(lbAfter);

			var thenBody = ifn.then_body;
			var elseBody = ifn.else_body;
			if (thenBody != null) ProcessNode(thenBody);
			if (elseBody != null) ProcessNode(elseBody);

			var result = new statement_list();

			if (elseBody == null)
			{
				result.Add(new if_node(
					new un_expr(ifn.condition, Operators.LogicalNOT, ifn.source_context),
					new goto_statement(lbAfter, null),
					null, null));
				if (thenBody != null) result.Add(thenBody);
				result.Add(new labeled_statement(lbAfter, new empty_statement(), null));
			}
			else
			{
				result.Add(new if_node(
					new un_expr(ifn.condition, Operators.LogicalNOT, ifn.source_context),
					new goto_statement(lbElse, null),
					null, null));
				if (thenBody != null) result.Add(thenBody);
				result.Add(new goto_statement(lbAfter, null));
				result.Add(new labeled_statement(lbElse, new empty_statement(), null));
				result.Add(elseBody);
				result.Add(new labeled_statement(lbAfter, new empty_statement(), null));
			}

			ReplaceStatement(ifn, result);
			Log($"[Lowering] LowerIf done: labels=[{lbElse.name},{lbAfter.name}]");
		}

		private void LowerWhile(while_node wn)
		{
			var n = whileCounter++;
			Log($"[Lowering] LowerWhile: whileCounter={n}");
			var lbStart = new ident("lbwhile_" + n, wn.source_context);
			var lbBreak = new ident("lbwhile_break_" + n, wn.source_context);
			var lbCont = new ident("lbwhile_continue_" + n, wn.source_context);
			AllLabels.Add(lbStart);
			AllLabels.Add(lbBreak);
			AllLabels.Add(lbCont);

			var body = wn.statements;
			if (body != null) ProcessNode(body);

			if (body != null)
			{
				var bcVis = new ReplaceBreakContinueWithGotoLabelVisitor(
					new goto_statement(lbCont, null),
					new goto_statement(lbBreak, null));
				bcVis.ProcessNode(body);
			}

			var result = new statement_list();
			result.Add(new labeled_statement(lbStart, new empty_statement(), null));
			result.Add(new if_node(
				new un_expr(wn.expr, Operators.LogicalNOT, wn.source_context),
				new goto_statement(lbBreak, null),
				null, null));
			if (body != null) result.Add(body);
			result.Add(new labeled_statement(lbCont, new empty_statement(), null));
			result.Add(new goto_statement(lbStart, null));
			result.Add(new labeled_statement(lbBreak, new empty_statement(), null));

			ReplaceStatement(wn, result);
			Log($"[Lowering] LowerWhile done: labels=[{lbStart.name},{lbBreak.name},{lbCont.name}]");
		}

		private void LowerRepeat(repeat_node rn)
		{
			var n = repeatCounter++;
			Log($"[Lowering] LowerRepeat: repeatCounter={n}");
			var lbStart = new ident("lbrepeat_" + n, rn.source_context);
			var lbBreak = new ident("lbrepeat_break_" + n, rn.source_context);
			var lbCont = new ident("lbrepeat_continue_" + n, rn.source_context);
			AllLabels.Add(lbStart);
			AllLabels.Add(lbBreak);
			AllLabels.Add(lbCont);

			var body = rn.statements;
			if (body != null) ProcessNode(body);

			if (body != null)
			{
				var bcVis = new ReplaceBreakContinueWithGotoLabelVisitor(
					new goto_statement(lbCont, null),
					new goto_statement(lbBreak, null));
				bcVis.ProcessNode(body);
			}

			var result = new statement_list();
			result.Add(new labeled_statement(lbStart, new empty_statement(), null));
			if (body != null) result.Add(body);
			result.Add(new labeled_statement(lbCont, new empty_statement(), null));
			result.Add(new if_node(
				new un_expr(rn.expr, Operators.LogicalNOT, rn.source_context),
				new goto_statement(lbStart, null),
				null, null));
			result.Add(new labeled_statement(lbBreak, new empty_statement(), null));

			ReplaceStatement(rn, result);
			Log($"[Lowering] LowerRepeat done: labels=[{lbStart.name},{lbBreak.name},{lbCont.name}]");
		}

		private void LowerFor(for_node fn)
		{
			var n = forCounter++;
			Log($"[Lowering] LowerFor: forCounter={n}, create_loop_variable={fn.create_loop_variable}, cycle_type={fn.cycle_type}");
			var lbStart = new ident("lbfor_" + n, fn.source_context);
			var lbBreak = new ident("lbfor_break_" + n, fn.source_context);
			var lbCont = new ident("lbfor_continue_" + n, fn.source_context);
			AllLabels.Add(lbStart);
			AllLabels.Add(lbBreak);
			AllLabels.Add(lbCont);

			var body = fn.statements;
			if (body != null) ProcessNode(body);

			if (body != null)
			{
				var bcVis = new ReplaceBreakContinueWithGotoLabelVisitor(
					new goto_statement(lbCont, null),
					new goto_statement(lbBreak, null));
				bcVis.ProcessNode(body);
			}

			var loopVar = fn.loop_variable;
			var result = new statement_list();

			if (fn.create_loop_variable)
			{
				result.Add(new var_statement(new var_def_statement(
					new ident_list(loopVar),
					fn.type_name,
					fn.initial_value,
					definition_attribute.None, false), fn.source_context));
			}
			else
			{
				result.Add(new assign(loopVar, fn.initial_value,
					Operators.Assignment, false, fn.source_context));
			}

			var finishTmp = new ident(gen.GenerateName("$finish$"), fn.finish_value.source_context);
			result.Add(new var_statement(new var_def_statement(
				new ident_list(finishTmp),
				null,
				fn.finish_value,
				definition_attribute.None, false), fn.source_context));

			var checkCond1 = (fn.cycle_type == for_cycle_type.to)
				? bin_expr.Greater(loopVar, finishTmp)
				: bin_expr.Less(loopVar, finishTmp);
			result.Add(new if_node(checkCond1,
				new goto_statement(lbBreak, null), null, null));

			result.Add(new labeled_statement(lbStart, new empty_statement(), null));
			if (body != null) result.Add(body);
			result.Add(new labeled_statement(lbCont, new empty_statement(), null));

			var checkCond2 = (fn.cycle_type == for_cycle_type.to)
				? bin_expr.GreaterEqual(loopVar, finishTmp)
				: bin_expr.LessEqual(loopVar, finishTmp);
			result.Add(new if_node(checkCond2,
				new goto_statement(lbBreak, null), null, null));

			var incDecName = (fn.cycle_type == for_cycle_type.to) ? "Inc" : "Dec";
			result.Add(new procedure_call(new method_call(
				new ident(incDecName),
				new expression_list(loopVar),
				null), null));

			result.Add(new goto_statement(lbStart, null));
			result.Add(new labeled_statement(lbBreak, new empty_statement(), null));

			ReplaceStatement(fn, result);
			Log($"[Lowering] LowerFor done: labels=[{lbStart.name},{lbBreak.name},{lbCont.name}], finishTmp={finishTmp.name}");
		}

		private void LowerForeach(foreach_stmt fes)
		{
			var n = foreachCounter++;
			Log($"[Lowering] LowerForeach: foreachCounter={n}, type_name={fes.type_name?.GetType().Name}, ident={fes.identifier?.name}");
			var lbStart = new ident("lbforeach_" + n, fes.source_context);
			var lbBreak = new ident("lbforeach_break_" + n, fes.source_context);
			var lbCont = new ident("lbforeach_continue_" + n, fes.source_context);
			AllLabels.Add(lbStart);
			AllLabels.Add(lbBreak);
			AllLabels.Add(lbCont);

			var body = fes.stmt;
			if (body != null) ProcessNode(body);

			if (body != null)
			{
				var bcVis = new ReplaceBreakContinueWithGotoLabelVisitor(
					new goto_statement(lbCont, null),
					new goto_statement(lbBreak, null));
				bcVis.ProcessNode(body);
			}

			var result = new statement_list();

			var collIdent = new ident(gen.GenerateName("$coll$"), fes.source_context);
			result.Add(new var_statement(new var_def_statement(
				new ident_list(collIdent),
				null,
				fes.in_what,
				definition_attribute.None, false), fes.source_context));

			var enumeratorIdent = new ident(gen.GenerateName("$enumerator$"), fes.source_context);
			result.Add(new var_statement(new var_def_statement(
				new ident_list(enumeratorIdent),
				null,
				new method_call(
					new dot_node(collIdent, new ident("GetEnumerator", null), null),
					new expression_list(), null),
				definition_attribute.None, false), fes.source_context));

			result.Add(new labeled_statement(lbStart, new empty_statement(), null));

			result.Add(new if_node(
				new un_expr(
					new method_call(
						new dot_node(enumeratorIdent, new ident("MoveNext", null), null),
						new expression_list(), null),
					Operators.LogicalNOT, null),
				new goto_statement(lbBreak, null),
				null, null));

			var currentExpr = new dot_node(enumeratorIdent, new ident("Current", null), null);
			result.Add(new var_statement(new var_def_statement(
				new ident_list(fes.identifier),
				fes.type_name,
				currentExpr,
				definition_attribute.None, false), fes.source_context));
			if (body != null) result.Add(body);

			result.Add(new labeled_statement(lbCont, new empty_statement(), null));
			result.Add(new goto_statement(lbStart, null));
			result.Add(new labeled_statement(lbBreak, new empty_statement(), null));

			ReplaceStatement(fes, result);
			Log($"[Lowering] LowerForeach done: labels=[{lbStart.name},{lbBreak.name},{lbCont.name}], coll={collIdent.name}, enum={enumeratorIdent.name}");
		}

		private void LowerCase(case_node csn)
		{
			var n = csn.conditions?.variants?.Count ?? 0;
			Log($"[Lowering] LowerCase: variants={n}");
			var result = new statement_list();

			var paramTmp = new ident(gen.GenerateName("$case$"), csn.param.source_context);
			result.Add(new var_statement(new var_def_statement(
				new ident_list(paramTmp),
				null,
				csn.param,
				definition_attribute.None, false), csn.source_context));

			statement currentElse = csn.else_statement;

			for (int i = csn.conditions.variants.Count - 1; i >= 0; --i)
			{
				var cv = csn.conditions.variants[i];
				var execBody = cv.exec_if_true;
				if (execBody != null) ProcessNode(execBody);

				var cond = CreateCaseVariantCondition(paramTmp, cv.conditions);
				currentElse = new if_node(cond, execBody, currentElse, csn.source_context);
			}

			if (currentElse != null) result.Add(currentElse);

			ReplaceStatement(csn, result);
			Log($"[Lowering] LowerCase done: paramTmp={paramTmp.name}");
		}

		private expression CreateCaseVariantCondition(
			expression param, expression_list conditions)
		{
			expression res = new bool_const(false, null);
			foreach (var c in conditions.expressions)
			{
				var cur = c is diapason_expr diap
					? (expression)new bin_expr(
						new bin_expr(param, diap.left, Operators.GreaterEqual, null),
						new bin_expr(param, diap.right, Operators.LessEqual, null),
						Operators.LogicalAND, null)
					: new bin_expr(param, c, Operators.Equal, null);
				res = new bin_expr(res, cur, Operators.LogicalOR, null);
			}
			return res;
		}

		private static bool ContainsAwait(syntax_tree_node node)
		{
			var v = new AwaitPresenceVisitor();
			v.ProcessNode(node);
			return v.Found;
		}

		private class AwaitPresenceVisitor : WalkingVisitorNew
		{
			public bool Found { get; private set; }
			public override void visit(await_expr aw) { Found = true; }
		}
	}
}