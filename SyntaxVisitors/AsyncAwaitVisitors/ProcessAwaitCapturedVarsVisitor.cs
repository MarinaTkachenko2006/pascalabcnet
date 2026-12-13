// ProcessAsyncCapturedVarsVisitor.cs
// Copyright (c) Ivan Bondarev, Stanislav Mikhalkovich (for details please see \doc\copyright.txt)
// This code is distributed under the GNU LGPL (for details please see \doc\license.txt)
using System;
using System.Collections.Generic;
using System.Linq;
using PascalABCCompiler;
using PascalABCCompiler.CoreUtils;
using PascalABCCompiler.Errors;
using PascalABCCompiler.SyntaxTree;

namespace SyntaxVisitors
{
	/// <summary>
	/// Собирает имена СТАТИЧЕСКИХ членов класса C1.
	/// </summary>
	internal class CollectClassStaticMembersVisitor : WalkingVisitorNew
	{
		private readonly string _className;
		public readonly HashSet<string> StaticMembers = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

		public CollectClassStaticMembersVisitor(string className)
		{
			_className = className;
		}

		public override void visit(class_definition cd)
		{
			var td = cd.Parent as type_declaration;
			if (td?.type_name?.name?.ToLower() != _className.ToLower())
				return;
			if (cd.body == null) return;

			foreach (var section in cd.body.class_def_blocks)
			{
				if (section?.members == null) continue;
				foreach (var member in section.members)
				{
					if (member is var_def_statement vds && vds.vars != null)
					{
						if (vds.var_attr == definition_attribute.Static)
							foreach (var id in vds.vars.idents)
								StaticMembers.Add(id.name);
					}
					else if (member is procedure_definition pd2)
					{
						if (pd2.proc_header != null && pd2.proc_header.class_keyword)
						{
							var name = pd2.proc_header.name?.meth_name?.name;
							if (name != null) StaticMembers.Add(name);
						}
					}
					else if (member is procedure_header ph)
					{
						if (ph.class_keyword)
						{
							var name = ph.name?.meth_name?.name;
							if (name != null) StaticMembers.Add(name);
						}
					}
				}
			}
		}
	}

	public class ProcessAsyncCapturedVarsVisitor : BaseChangeVisitor
	{
		private readonly GeneratedNamesManager gen;

		private bool hasResult;
		private type_definition resultType;
		private bool isInstanceMethod;
		private bool isInClass;
		private bool isStaticMethod;
		private ident className;
		private class_definition classDef;
		private type_declaration typeDecl;
		private type_declarations typeDecls;
		private declarations decls;

		private Dictionary<string, CapturedVarInfo> captured;
		private IEnumerable<var_def_statement> localDefs;
		private List<ident> loweringLabels;
		private ident smClassName;

		private procedure_definition pd_current;

		public bool HasResult => hasResult;

		private static void Log(string s)
		{
			System.IO.File.AppendAllText(@"C:\temp\async_log.txt", s + "\n");
		}

		public static ProcessAsyncCapturedVarsVisitor Create(GeneratedNamesManager gen)
			=> new ProcessAsyncCapturedVarsVisitor(gen);

		private ProcessAsyncCapturedVarsVisitor(GeneratedNamesManager gen) { this.gen = gen; }

		// ============================================================
		// Точка входа
		// ============================================================
		public override void visit(procedure_definition pd)
		{
			Log($"[P] ================= visit(pd) START =================");
			Log($"[P] name={pd.proc_header?.name?.meth_name?.name}, IsAsync={pd.proc_header?.IsAsync}, " +
				$"headerType={pd.proc_header?.GetType().Name}, class_keyword={pd.proc_header?.class_keyword}");

			if (!pd.proc_header.IsAsync)
			{
				base.visit(pd);
				return;
			}

			// 1. Окружение
			classDef = UpperTo<class_definition>();
			isInClass = classDef != null;

			if (isInClass)
			{
				typeDecl = classDef.Parent as type_declaration;
				typeDecls = typeDecl?.Parent as type_declarations;
				className = typeDecl?.type_name;
			}
			decls = UpperTo<declarations>();

			// static vs instance
			isStaticMethod = pd.proc_header.class_keyword;
			isInstanceMethod = isInClass && !isStaticMethod;

			var compilationUnit = UpperTo<compilation_unit>();

			Log($"[P] env: isInClass={isInClass}, isInstance={isInstanceMethod}, isStatic={isStaticMethod}, " +
				$"className={className?.name}, decls={(decls != null)}, " +
				$"typeDecls={(typeDecls != null)}, compilationUnit={(compilationUnit != null)}");

			// 2. Нормализация
			NormalizeAsyncReturnType(pd);
			var (hr, rt) = GetReturnInfo(pd);
			hasResult = hr;
			resultType = rt;
			Log($"[P] returnInfo: hasResult={hasResult}, resultType={resultType?.GetType().Name}");

			// 3. Lowering
			AddBeginEndsVisitor.Accept(pd);
			var lowering = new AwaitLoweringVisitor(gen);
			lowering.ProcessNode(pd);
			loweringLabels = lowering.AllLabels;
			DeleteRedundantBeginEnds.Accept(pd);
			Log($"[P] lowering done: labels=[{string.Join(",", loweringLabels.Select(l => l.name))}]");

			// 4. Захват и замена
			captured = new Dictionary<string, CapturedVarInfo>(StringComparer.OrdinalIgnoreCase);
			CaptureLocalsAndParameters(pd);
			Log($"[P] captured keys=[{string.Join(",", captured.Keys)}]");
			Log($"[P] localDefs count={localDefs?.Count() ?? 0}");

			ReplaceNamesInBody(pd, compilationUnit);
			Log($"[P] after ReplaceNamesInBody: hasAwait in body = {HasAwaitRecursive(pd.proc_body)}");

			// 5. Генерация casync_N
			pd_current = pd;
			smClassName = new ident(gen.GenerateName("casync_"), pd.source_context);
			Log($"[P] smClassName={smClassName.name}");

			var smClass = BuildStateMachineClass(pd);
			var wrapperBody = BuildWrapperBody();

			// wrapperHeader — клон pd.proc_header
			var wrapperHeader = (procedure_header)pd.proc_header.TypedClone();
			// для метода класса — устанавливаем class_name (обёртка — метод C1)
			if (isInClass && className != null && wrapperHeader.name != null)
			{
				wrapperHeader.name.class_name = className;
				Log($"[P] wrapperHeader.name.class_name := {className.name}");
			}
			// class_keyword (static) уже склонирован из pd.proc_header.TypedClone() —
			// но на всякий случай явно продублируем
			wrapperHeader.class_keyword = pd.proc_header.class_keyword;
			Log($"[P] wrapperHeader.class_keyword := {wrapperHeader.class_keyword}");

			// 6. Вставка
			if (!isInClass)
			{
				Log($"[P] top-level: inserting casync_N before pd");
				var cct = new type_declarations(
					new type_declaration(smClassName, smClass));
				if (decls != null)
					decls.InsertBefore(pd, cct);
				else
				{
					var node = pd.Parent;
					while (node != null && !(node is declarations))
						node = node.Parent;
					if (node is declarations d) d.InsertBefore(pd, cct);
				}
				pd.proc_body = new block(null, wrapperBody, null);
				Log($"[P] top-level: pd body replaced with wrapper");
			}
			else
			{
				if (typeDecls == null)
					throw new InvalidOperationException(
						"Cannot find type_declarations for async method class");

				Log($"[P] class method: type_declarations count before={typeDecls.types_decl.Count}");
				var smTypeDecl = new type_declaration(smClassName, smClass);
				typeDecls.types_decl.Add(smTypeDecl);
				Log($"[P] class method: type_declarations count after={typeDecls.types_decl.Count}");

				var implDef = new procedure_definition(
					wrapperHeader, new block(null, wrapperBody, null), false, null);
				Log($"[P] class method: implDef built (class_name={implDef.proc_header.name?.class_name?.name}, " +
					$"class_keyword={implDef.proc_header.class_keyword})");

				// forwardHeader — клон БЕЗ class_name (избегаем «Ожидалось имя интерфейса»),
				// но с class_keyword (для static) и attr_forward
				var forwardHeader = (procedure_header)pd.proc_header.TypedClone();
				forwardHeader.name.class_name = null;
				forwardHeader.class_keyword = pd.proc_header.class_keyword;
				forwardHeader.proc_attributes.Add(
					new procedure_attribute(proc_attribute.attr_forward));
				var forwardDef = new procedure_definition(forwardHeader, null, false, null);
				Log($"[P] class method: forwardDef built (class_keyword={forwardDef.proc_header.class_keyword})");

				Replace(pd, forwardDef);
				Log($"[P] class method: Replace(pd, forwardDef) DONE");

				decls.Add(implDef);
				Log($"[P] class method: decls.Add(implDef) DONE (decls.Count={decls.Count})");
			}

			pd.proc_header.IsAsync = false;
			pd_current = null;
			Log($"[P] ================= visit(pd) END =================");
		}

		// ============================================================
		// HasAwaitRecursive
		// ============================================================
		private static bool HasAwaitRecursive(syntax_tree_node node)
		{
			if (node == null) return false;
			if (node is await_expr) return true;
			for (int i = 0; i < node.subnodes_count; i++)
				if (HasAwaitRecursive(node[i])) return true;
			return false;
		}

		// ============================================================
		// Нормализация
		// ============================================================
		private static void NormalizeAsyncReturnType(procedure_definition pd)
		{
			if (pd.proc_header is function_header fh)
			{
				var rt = fh.return_type;
				if (rt == null) { fh.return_type = MakeTaskReference(fh.source_context); return; }

				string name;
				if (rt is named_type_reference nr)
					name = string.Join(".", nr.names.Select(i => i.name)).ToLower();
				else if (rt is template_type_reference ttr)
					name = string.Join(".", ttr.name.names.Select(i => i.name)).ToLower();
				else
					return;

				if (name == "task" || name == "system.threading.tasks.task") return;
				if (name == "valuetask" || name == "system.threading.tasks.valuetask") return;
				if (name == "void") { fh.return_type = MakeTaskReference(rt.source_context); return; }

				var taskName = new named_type_reference(
					new List<ident> {
						new ident("System"), new ident("Threading"),
						new ident("Tasks"), new ident("Task")
					}, rt.source_context);

				fh.return_type = new template_type_reference(
					taskName, new template_param_list(rt, rt.source_context), rt.source_context);
				return;
			}

			if (pd.proc_header is procedure_header ph)
			{
				var taskName = new named_type_reference(
					new List<ident> {
						new ident("System"), new ident("Threading"),
						new ident("Tasks"), new ident("Task")
					}, ph.source_context);

				pd.proc_header = new function_header(
					ph.attr_list, ph.parameters, ph.proc_attributes, ph.name,
					ph.of_object, ph.class_keyword, ph.template_args, ph.where_defs,
					taskName, ph.source_context);
			}
		}

		private static named_type_reference MakeTaskReference(SourceContext sc)
		{
			return new named_type_reference(
				new List<ident> {
					new ident("System"), new ident("Threading"),
					new ident("Tasks"), new ident("Task")
				}, sc);
		}

		private static (bool hasResult, type_definition resultType) GetReturnInfo(procedure_definition pd)
		{
			if (!(pd.proc_header is function_header fh)) return (false, null);
			var rt = fh.return_type;
			if (rt == null) return (false, null);

			if (rt is template_type_reference ttr)
			{
				var name = string.Join(".", ttr.name.names.Select(i => i.name)).ToLower();
				if (name == "task" || name == "system.threading.tasks.task")
					return (true, ttr.params_list.params_list[0]);
				if (name == "valuetask" || name == "system.threading.tasks.valuetask")
					return (true, ttr.params_list.params_list[0]);
			}
			if (rt is named_type_reference nr)
			{
				var name = string.Join(".", nr.names.Select(i => i.name)).ToLower();
				if (name == "task" || name == "system.threading.tasks.task") return (false, null);
				if (name == "void") return (false, null);
			}
			return (false, null);
		}

		// ============================================================
		// Захват
		// ============================================================
		private void CaptureLocalsAndParameters(procedure_definition pd)
		{
			var fps = pd.proc_header.parameters?.params_list;
			if (fps != null)
			{
				foreach (var tp in fps)
				{
					if (tp?.idents == null) continue;
					foreach (var id in tp.idents.idents)
					{
						captured[id.name] = new CapturedVarInfo
						{
							OriginalName = id.name,
							FieldName = AsyncCapturedNamesHelper.MakeCapturedParameterFieldName(id.name),
							SyntacticType = tp.vars_type,
							Initializer = null,
							IsParameter = true,
						};
						Log($"[C] param: {id.name} -> {captured[id.name].FieldName}");
					}
				}
			}

			// Self — только для instance
			if (isInstanceMethod)
			{
				captured["self"] = new CapturedVarInfo
				{
					OriginalName = "Self",
					FieldName = AsyncCapturedNamesHelper.SelfFieldName,
					SyntacticType = null,
					Initializer = null,
					IsParameter = false,
					IsSelf = true,
				};
				Log($"[C] self -> {AsyncCapturedNamesHelper.SelfFieldName}");
			}

			if (hasResult)
			{
				captured["result"] = new CapturedVarInfo
				{
					OriginalName = "Result",
					FieldName = AsyncCapturedNamesHelper.ResultFieldName,
					SyntacticType = resultType,
					Initializer = null,
					IsResult = true,
				};
				Log($"[C] result -> {AsyncCapturedNamesHelper.ResultFieldName}");
			}

			var dld = MoveAllLocalDefsToLists.Accept(pd);
			localDefs = dld.LocalDeletedDefs;
			Log($"[C] localDefs count={localDefs.Count()}");

			foreach (var vds in localDefs)
			{
				if (vds?.vars == null) continue;
				foreach (var id in vds.vars.idents)
				{
					if (captured.ContainsKey(id.name)) continue;
					captured[id.name] = new CapturedVarInfo
					{
						OriginalName = id.name,
						FieldName = AsyncCapturedNamesHelper.MakeCapturedLocalFieldName(id.name),
						SyntacticType = vds.vars_type,
						Initializer = vds.inital_value,
					};
					Log($"[C] local: {id.name} -> {captured[id.name].FieldName}");
				}
			}
		}

		// ============================================================
		// Замена имён
		// ============================================================
		private void ReplaceNamesInBody(procedure_definition pd, compilation_unit compilationUnit)
		{
			var collectedLocalsNames = new HashSet<string>();
			var collectedFormalParamsNames = new HashSet<string>();
			var collectedInstanceClassMembers = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
			var collectedStaticClassMembers = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
			var collectedUnitGlobals = new HashSet<string>();

			// 1) Локали
			foreach (var vds in localDefs ?? Enumerable.Empty<var_def_statement>())
				if (vds?.vars != null)
					collectedLocalsNames.UnionWith(vds.vars.idents.Select(id => id.name.ToLower()));

			if (hasResult) collectedLocalsNames.Add("result");
			if (isInstanceMethod) collectedLocalsNames.Add("self");

			// 2) Параметры
			var fps = pd.proc_header.parameters?.params_list;
			if (fps != null)
				foreach (var tp in fps)
					if (tp?.idents != null)
						collectedFormalParamsNames.UnionWith(tp.idents.idents.Select(id => id.name.ToLower()));

			// 3) Члены текущего класса и предков — через CollectAllClassMembersVisitor
			if (className != null && compilationUnit != null)
			{
				var cmVis = new CollectAllClassMembersVisitor(compilationUnit);
				cmVis.CollectForClass(className.name, classDef);

				collectedInstanceClassMembers.UnionWith(cmVis.InstanceMembers);
				collectedStaticClassMembers.UnionWith(cmVis.StaticMembers);
			}

			// 4) Глобалы
			if (compilationUnit != null)
			{
				var gVis = new CollectUnitGlobalsVisitor();
				compilationUnit.visit(gVis);
				collectedUnitGlobals.UnionWith(gVis.CollectedGlobals.Select(id => id.name.ToLower()));
			}

			Log($"[R] locals=[{string.Join(",", collectedLocalsNames)}], " +
				$"params=[{string.Join(",", collectedFormalParamsNames)}], " +
				$"instance=[{string.Join(",", collectedInstanceClassMembers)}], " +
				$"static=[{string.Join(",", collectedStaticClassMembers)}], " +
				$"globals=[{string.Join(",", collectedUnitGlobals)}]");

			// 5) Карты
			var capturedLocalsMap = new Dictionary<string, string>();
			var capturedFormalParamsMap = new Dictionary<string, string>();

			foreach (var kv in captured)
			{
				if (kv.Value.IsParameter)
					capturedFormalParamsMap[kv.Key] = kv.Value.FieldName;
				else
					capturedLocalsMap[kv.Key] = kv.Value.FieldName;
			}

			// 6) Запуск визитора
			var replacer = new ReplaceCapturedVariablesForAsyncVisitor(
				collectedLocalsNames,
				collectedFormalParamsNames,
				collectedInstanceClassMembers,
				collectedStaticClassMembers,
				collectedUnitGlobals,
				capturedLocalsMap,
				capturedFormalParamsMap,
				isInClassMethod: isInClass,
				isStaticMethod: isStaticMethod,
				className: className);

			(pd.proc_body as block)?.program_code?.visit(replacer);
			Log($"[R] ReplaceNamesInBody END; hasAwait = {HasAwaitRecursive(pd.proc_body)}");
		}

		// ============================================================
		// BuildStateMachineClass
		// ============================================================
		private class_definition BuildStateMachineClass(procedure_definition pd)
		{
			var cm = class_members.Public;

			cm.Add(new var_def_statement(AsyncCapturedNamesHelper.StateFieldName, "integer"));
			cm.Add(new var_def_statement(AsyncCapturedNamesHelper.TcsFieldName, TcsTypeReference()));
			if (hasResult)
				cm.Add(new var_def_statement(AsyncCapturedNamesHelper.ResultFieldName, resultType));

			foreach (var kv in captured)
			{
				var info = kv.Value;
				if (info.IsResult) continue;

				type_definition fieldType;
				if (info.SyntacticType != null)
				{
					fieldType = info.SyntacticType;
				}
				else if (info.IsSelf)
				{
					if (className != null)
						fieldType = new named_type_reference(
							new ident(className.name, pd.proc_header.source_context),
							pd.proc_header.source_context);
					else
						fieldType = new await_unknown_expr_type(
							new ident("Self", pd.proc_header.source_context),
							pd.proc_header.source_context);
				}
				else if (info.Initializer != null)
				{
					fieldType = new await_unknown_expr_type(
						info.Initializer, info.Initializer.source_context);
				}
				else
				{
					throw new InvalidOperationException(
						$"Captured variable '{info.OriginalName}' has no type and no initializer");
				}

				cm.Add(new var_def_statement(
					new ident_list(new ident(info.FieldName)),
					fieldType, null, definition_attribute.None, false, null));
				Log($"[S] added field: {info.FieldName} (type={fieldType?.GetType().Name})");
			}

			var awaits = new List<AwaitPoint>();
			if (pd_current?.proc_body is block body)
			{
				var collector = new AwaitCollector();
				body.visit(collector);
				awaits = collector.Points;
			}
			Log($"[S] awaits collected: {awaits.Count}");

			foreach (var aw in awaits)
			{
				var awaiterName = AsyncCapturedNamesHelper.MakeAwaiterFieldName(aw.Index);
				var target = AwaitTarget(aw.ExprToQCE);
				var awaiterTypeNode = new await_unknown_expr_type(
					new method_call(
						new dot_node(target,
							new ident("GetAwaiter", aw.ExprToQCE.source_context),
							aw.ExprToQCE.source_context),
						new expression_list(), aw.ExprToQCE.source_context),
					aw.ExprToQCE.source_context);

				cm.Add(new var_def_statement(
					new ident_list(new ident(awaiterName, aw.ExprToQCE.source_context)),
					awaiterTypeNode, null, definition_attribute.None, false,
					aw.ExprToQCE.source_context));

				if (aw.ResultUsed)
				{
					var tempName = AsyncCapturedNamesHelper.MakeAwaitTempName(aw.Index);
					var tempType = new await_unknown_expr_type(
						new method_call(
							new dot_node(new ident(awaiterName, aw.ExprToQCE.source_context),
										 new ident("GetResult", aw.ExprToQCE.source_context),
										 aw.ExprToQCE.source_context),
							new expression_list(), aw.ExprToQCE.source_context),
						aw.ExprToQCE.source_context);

					cm.Add(new var_def_statement(
						new ident_list(new ident(tempName, aw.ExprToQCE.source_context)),
						tempType, null, definition_attribute.None, false,
						aw.ExprToQCE.source_context));
				}
			}

			var moveNextBody = BuildMoveNextBody(awaits);
			var moveNextHeader = new procedure_header(
				new formal_parameters(new List<typed_parameters>(), null),
				new procedure_attributes_list(new List<procedure_attribute>(), null),
				new method_name(new List<ident>(), null, new ident("MoveNext"), null, null),
				false, false, null, null, null);

			cm.Add(new procedure_definition(moveNextHeader, moveNextBody, false, null));
			cm.Add(procedure_definition.EmptyDefaultConstructor);

			return SyntaxTreeBuilder.BuildClassDefinition(new class_members[] { cm });
		}

		// ============================================================
		// BuildMoveNextBody
		// ============================================================
		private block BuildMoveNextBody(List<AwaitPoint> awaits)
		{
			var stl = new statement_list();

			stl.Add(new if_node(
				new bin_expr(
					new ident(AsyncCapturedNamesHelper.StateFieldName),
					new int32_const(-2), Operators.Equal),
				new procedure_call(new ident("exit"), true, null),
				null, null));

			for (var i = 1; i <= awaits.Count; i++)
				stl.Add(new if_node(
					new bin_expr(
						new ident(AsyncCapturedNamesHelper.StateFieldName),
						new int32_const(i), Operators.Equal),
					new goto_statement(new ident("lbstate_" + i), null),
					null, null));

			stl.Add(new goto_statement(new ident("lbstate_0"), null));
			stl.Add(new labeled_statement(new ident("lbstate_0"),
										  new empty_statement(), null));

			if (pd_current?.proc_body is block bb && bb.program_code != null)
			{
				Log($"[M] program_code subnodes={bb.program_code.subnodes.Count}, hasAwait={HasAwaitRecursive(bb.program_code)}");
				var rewriter = new MoveNextBodyRewriter(this, awaits);
				var rewritten = rewriter.ProcessList(bb.program_code);
				if (rewritten != null)
					foreach (var s in rewritten.subnodes)
						stl.Add(s);
			}

			stl.Add(new assign(
				new ident(AsyncCapturedNamesHelper.StateFieldName),
				new int32_const(-2), Operators.Assignment, false), null);

			if (hasResult)
				stl.Add(new procedure_call(new method_call(
					new dot_node(new ident(AsyncCapturedNamesHelper.TcsFieldName),
								 new ident("SetResult")),
					new expression_list(new ident(AsyncCapturedNamesHelper.ResultFieldName)),
					null), null));
			else
				stl.Add(new procedure_call(new method_call(
					new dot_node(new ident(AsyncCapturedNamesHelper.TcsFieldName),
								 new ident("SetResult")),
					new expression_list(new bool_const(true)), null), null));

			var defs = new declarations();
			var labelIdents = Enumerable.Range(0, awaits.Count + 1)
				.Select(i => new ident("lbstate_" + i))
				.Concat(loweringLabels ?? Enumerable.Empty<ident>())
				.ToList();
			defs.Add(new label_definitions(new ident_list(labelIdents)));
			Log($"[M] label_definitions=[{string.Join(",", labelIdents.Select(l => l.name))}]");
			return new block(defs, stl, null);
		}

		// ============================================================
		// BuildWrapperBody
		// ============================================================
		private statement_list BuildWrapperBody()
		{
			Log($"[W] BuildWrapperBody START (smClassName={smClassName.name}, isInstance={isInstanceMethod})");
			var stl = new statement_list();

			var smRef = new named_type_reference(
				new ident(smClassName.name, smClassName.source_context), null);
			var newSm = new new_expr(smRef, new expression_list(), false, null);

			stl.Add(new var_statement(new var_def_statement(
				new ident_list(new ident("$res")), smRef, newSm,
				definition_attribute.None, false), null));

			// Self — только для instance
			if (isInstanceMethod)
			{
				stl.Add(new assign(
					new dot_node(new ident("$res"),
								 new ident(AsyncCapturedNamesHelper.SelfFieldName, null)),
					new ident("Self", null),
					Operators.Assignment, false), null);
				Log($"[W] $res.{AsyncCapturedNamesHelper.SelfFieldName} := Self");
			}
			else
			{
				Log($"[W] static method — no Self assign");
			}

			foreach (var kv in captured)
			{
				var info = kv.Value;
				if (!info.IsParameter) continue;
				stl.Add(new assign(
					new dot_node(new ident("$res"), new ident(info.FieldName, null)),
					new ident(info.OriginalName, null),
					Operators.Assignment, false), null);
			}

			stl.Add(new assign(
				new dot_node(new ident("$res"), new ident(AsyncCapturedNamesHelper.TcsFieldName)),
				new new_expr(TcsTypeReference(), new expression_list(), false, null),
				Operators.Assignment, false), null);

			stl.Add(new assign(
				new dot_node(new ident("$res"), new ident(AsyncCapturedNamesHelper.StateFieldName)),
				new int32_const(-1), Operators.Assignment, false), null);

			stl.Add(new procedure_call(new method_call(
				new dot_node(new ident("$res"), new ident("MoveNext")),
				new expression_list(), null), null));

			stl.Add(new assign(new ident("Result"),
				new dot_node(
					new dot_node(new ident("$res"), new ident(AsyncCapturedNamesHelper.TcsFieldName)),
					new ident("Task")),
				Operators.Assignment, false), null);

			Log($"[W] BuildWrapperBody END, stmts={stl.subnodes.Count}");
			return stl;
		}

		private type_definition TcsTypeReference()
		{
			var tcsName = new named_type_reference(
				new List<ident> {
					new ident("System"), new ident("Threading"),
					new ident("Tasks"), new ident("TaskCompletionSource")
				}, null);

			var effectiveResultType = resultType ?? new named_type_reference(
				new ident("boolean", null), null);

			return new template_type_reference(
				tcsName, new template_param_list(effectiveResultType, null), null);
		}

		private static addressed_value AwaitTarget(expression e)
			=> e as addressed_value ?? new bracket_expr(e, e.source_context);
	}

	// ============================================================
	// MoveNextBodyRewriter
	// ============================================================
	internal class MoveNextBodyRewriter
	{
		private readonly ProcessAsyncCapturedVarsVisitor owner;
		private readonly List<AwaitPoint> awaits;
		private readonly HashSet<AwaitPoint> used = new HashSet<AwaitPoint>();

		public MoveNextBodyRewriter(ProcessAsyncCapturedVarsVisitor owner, List<AwaitPoint> awaits)
		{ this.owner = owner; this.awaits = awaits; }

		public AwaitPoint FindPoint(await_expr aw)
		{
			var pt = awaits.FirstOrDefault(p => ReferenceEquals(p.OriginalNode, aw));
			if (pt == null)
				throw new InvalidOperationException("Await point not found");
			if (!used.Add(pt))
				throw new InvalidOperationException(
					$"Await point {pt.Index} ({pt.LabelName}) processed twice");
			return pt;
		}

		public statement_list BuildAwaitStatementList(
			AwaitPoint pt, expression exprToQCE, bool includeGetResult, SourceContext sc)
		{
			var awaiterName = AsyncCapturedNamesHelper.MakeAwaiterFieldName(pt.Index);
			var stl = new statement_list();

			var target = exprToQCE as addressed_value ?? new bracket_expr(exprToQCE, sc);
			stl.Add(new assign(
				new ident(awaiterName, sc),
				new method_call(
					new dot_node(target, new ident("GetAwaiter", sc), sc),
					new expression_list(), sc),
				Operators.Assignment, false, sc), sc);

			stl.Add(new assign(
				new ident(AsyncCapturedNamesHelper.StateFieldName, sc),
				new int32_const(pt.Index + 1),
				Operators.Assignment, false, sc), sc);

			stl.Add(new procedure_call(new method_call(
				new dot_node(new ident(awaiterName, sc), new ident("OnCompleted", sc), sc),
				new expression_list(new ident("MoveNext", sc)), sc), sc), sc);

			stl.Add(new procedure_call(new ident("exit", sc), true, sc), sc);

			stl.Add(new labeled_statement(new ident(pt.LabelName, sc),
										  new empty_statement(), sc), sc);

			if (includeGetResult)
			{
				stl.Add(new assign(
					new ident(pt.TempName, sc),
					new method_call(
						new dot_node(new ident(awaiterName, sc),
									 new ident("GetResult", sc), sc),
						new expression_list(), sc),
					Operators.Assignment, false, sc), sc);
			}

			return stl;
		}

		public statement_list ProcessList(statement_list list)
		{
			if (list == null) return null;
			var result = new statement_list();
			foreach (var st in list.subnodes.ToArray())
				foreach (var s in ProcessStatement(st))
					result.Add(s);
			return result;
		}

		private IEnumerable<statement> ProcessStatement(statement st)
		{
			if (st == null) yield break;

			if (st is expression_as_statement eas && eas.expr is await_expr awStmt)
			{
				var pt0 = FindPoint(awStmt);
				foreach (var s in BuildAwaitStatementList(pt0, awStmt._subnode, false, awStmt.source_context).subnodes)
					yield return s;
				yield break;
			}

			if (st is return_statement ret)
			{
				foreach (var s in RewriteReturn(ret).subnodes)
					yield return s;
				yield break;
			}

			if (st is if_node ifn)
			{
				var localPrefix = new statement_list();
				new AwaitRewriter(this, localPrefix).ProcessNode(ifn.condition);

				var thenList = ProcessList(EnsureStatementList(ifn.then_body)) ?? new statement_list();
				var elseList = ifn.else_body != null
					? ProcessList(EnsureStatementList(ifn.else_body))
					: null;

				foreach (var p in localPrefix.subnodes) yield return p;
				yield return new if_node(ifn.condition, thenList, elseList, ifn.source_context);
				yield break;
			}

			var prefix = new statement_list();
			new AwaitRewriter(this, prefix).ProcessNode(st);
			foreach (var p in prefix.subnodes) yield return p;
			yield return st;
		}

		private statement_list RewriteReturn(return_statement ret)
		{
			var prefix = new statement_list();
			statement body;
			if (ret.expr != null && owner.HasResult)
				body = new assign(new ident(AsyncCapturedNamesHelper.ResultFieldName, ret.source_context),
					ret.expr, Operators.Assignment, false, ret.source_context);
			else
				body = new empty_statement();

			body.visit(new AwaitRewriter(this, prefix));

			var res = new statement_list();
			foreach (var p in prefix.subnodes) res.Add(p);
			if (!(body is empty_statement)) res.Add(body);
			res.Add(new procedure_call(new ident("exit", ret.source_context), true, ret.source_context));
			return res;
		}

		private static statement_list EnsureStatementList(statement st)
		{
			if (st == null) return null;
			if (st is statement_list sl) return sl;
			var list = new statement_list();
			list.Add(st);
			return list;
		}
	}

	// ============================================================
	// AwaitRewriter
	// ============================================================
	internal class AwaitRewriter : BaseChangeVisitor
	{
		private readonly MoveNextBodyRewriter owner;
		private readonly statement_list prefix;

		public AwaitRewriter(MoveNextBodyRewriter owner, statement_list prefix)
		{ this.owner = owner; this.prefix = prefix; }

		public override void visit(await_expr aw)
		{
			var pt = owner.FindPoint(aw);
			base.visit(aw._subnode);

			var ops = owner.BuildAwaitStatementList(
				pt, aw._subnode, includeGetResult: pt.ResultUsed, aw.source_context);
			foreach (var op in ops.subnodes) prefix.Add(op);

			var savedParent = aw.Parent;
			var newIdent = new ident(pt.TempName, aw.source_context);
			if (aw.Parent == null)
				throw new Exception("aw.Parent == null");
			Replace(aw, newIdent);
			newIdent.Parent = savedParent;
		}
	}
}