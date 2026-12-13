// Copyright (c) Ivan Bondarev, Stanislav Mikhalkovich (for details please see \doc\copyright.txt)
// This code is distributed under the GNU LGPL (for details please see \doc\license.txt)
using System;
using System.Collections.Generic;
using PascalABCCompiler;
using PascalABCCompiler.SyntaxTree;

namespace SyntaxVisitors
{
	/// <summary>
	/// Заменяет имена в теле async-метода (static или instance).
	///
	/// Для instance-членов C1 (и предков) — <>4__self.name;
	/// для static-членов C1 (и предков) — ClassName.name;
	/// локали/параметры/Self/Result — стандартные замены;
	/// имена типов, глобалы, правая часть dot_node — НЕ заменяются.
	/// </summary>
	public class ReplaceCapturedVariablesForAsyncVisitor : BaseChangeVisitor
	{
		private readonly ISet<string> CollectedLocals;
		private readonly ISet<string> CollectedFormalParams;

		// Только классификация: instance vs static. Тип/инициализатор не нужны.
		private readonly ISet<string> InstanceClassMembers;
		private readonly ISet<string> StaticClassMembers;

		private readonly ISet<string> CollectedUnitGlobals;

		private readonly IDictionary<string, string> CapturedLocalsMap;
		private readonly IDictionary<string, string> CapturedFormalParamsMap;

		private readonly bool IsInClassMethod;
		private readonly bool IsStaticMethod;

		private readonly ident ClassName;

		private static void Log(string s)
		{
			System.IO.File.AppendAllText(@"C:\temp\async_log.txt", s + "\n");
		}

		public ReplaceCapturedVariablesForAsyncVisitor(
			IEnumerable<string> locals,
			IEnumerable<string> formalParams,
			IEnumerable<string> instanceClassMembers,
			IEnumerable<string> staticClassMembers,
			IEnumerable<string> unitGlobals,
			IDictionary<string, string> localsMap,
			IDictionary<string, string> formalParamsMap,
			bool isInClassMethod,
			bool isStaticMethod,
			ident className)
		{
			CollectedLocals = new HashSet<string>(locals, StringComparer.OrdinalIgnoreCase);
			CollectedFormalParams = new HashSet<string>(formalParams, StringComparer.OrdinalIgnoreCase);
			InstanceClassMembers = new HashSet<string>(instanceClassMembers, StringComparer.OrdinalIgnoreCase);
			StaticClassMembers = new HashSet<string>(staticClassMembers, StringComparer.OrdinalIgnoreCase);
			CollectedUnitGlobals = new HashSet<string>(unitGlobals, StringComparer.OrdinalIgnoreCase);

			CapturedLocalsMap = new Dictionary<string, string>(localsMap, StringComparer.OrdinalIgnoreCase);
			CapturedFormalParamsMap = new Dictionary<string, string>(formalParamsMap, StringComparer.OrdinalIgnoreCase);

			IsInClassMethod = isInClassMethod;
			IsStaticMethod = isStaticMethod;
			ClassName = className;

			Log($"[Replacer] ctor: IsInClassMethod={IsInClassMethod}, IsStaticMethod={IsStaticMethod}, " +
				$"ClassName={ClassName?.name}, " +
				$"locals=[{string.Join(",", CollectedLocals)}], " +
				$"params=[{string.Join(",", CollectedFormalParams)}], " +
				$"instance=[{string.Join(",", InstanceClassMembers)}], " +
				$"static=[{string.Join(",", StaticClassMembers)}], " +
				$"globals=[{string.Join(",", CollectedUnitGlobals)}]");
		}

		public override void visit(labeled_statement ls)
		{
			ProcessNode(ls.to_statement);
		}

		public override void visit(goto_statement gt)
		{
			// имя метки не заменяется
		}

		public override void visit(ident id)
		{
			var idName = id.name.ToLower();
			var sc = id.source_context;

			Log($"[Replacer.visit(ident)] name={id.name}, parent={id.Parent?.GetType().Name}, " +
				$"parentIsDotRight={(id.Parent is dot_node dn0 && ReferenceEquals(dn0.right, id))}");

			// 1) Self — только для instance-метода
			if (idName == "self")
			{
				if (IsInClassMethod && !IsStaticMethod)
				{
					Replace(id, new ident(AsyncCapturedNamesHelper.SelfFieldName, sc));
					Log($"  -> Self: replaced with {AsyncCapturedNamesHelper.SelfFieldName}");
				}
				return;
			}

			// 2) Result
			if (idName == "result")
			{
				Replace(id, new ident(AsyncCapturedNamesHelper.ResultFieldName, sc));
				Log($"  -> Result: replaced with {AsyncCapturedNamesHelper.ResultFieldName}");
				return;
			}

			// 3) Локаль
			if (CollectedLocals.Contains(idName))
			{
				if (CapturedLocalsMap.TryGetValue(idName, out var mapped))
				{
					Replace(id, new ident(mapped, sc));
					Log($"  -> Local: replaced with {mapped}");
				}
				return;
			}

			// 4) Параметр
			if (CollectedFormalParams.Contains(idName))
			{
				if (CapturedFormalParamsMap.TryGetValue(idName, out var mapped))
				{
					Replace(id, new ident(mapped, sc));
					Log($"  -> Param: replaced with {mapped}");
				}
				return;
			}

			// 5) Уже захвачено
			if (id.name.StartsWith("<")) return;

			// 6) Правая часть dot_node — не трогаем
			var parent = id.Parent;
			if (parent is dot_node dn && ReferenceEquals(dn.right, id))
			{
				Log($"  -> Right of dot_node: skipped");
				return;
			}

			// 7) Член ТЕКУЩЕГО класса (или предка)
			if (IsInClassMethod && ClassName != null)
			{
				if (StaticClassMembers.Contains(idName))
				{
					// static-член — через имя класса
					Replace(id, new dot_node(
						new ident(ClassName.name, sc),
						new ident(id.name, sc),
						sc));
					Log($"  -> Static class member: replaced with {ClassName.name}.{id.name}");
					return;
				}

				if (InstanceClassMembers.Contains(idName))
				{
					if (IsStaticMethod)
					{
						// instance-член в static-методе — семантика выдаст ошибку;
						// не трогаем, чтобы сообщение было корректным
						Log($"  -> Instance class member in static method: not replaced (will error in semantic)");
						return;
					}
					Replace(id, new dot_node(
						new ident(AsyncCapturedNamesHelper.SelfFieldName, sc),
						new ident(id.name, sc),
						sc));
					Log($"  -> Instance class member: replaced with {AsyncCapturedNamesHelper.SelfFieldName}.{id.name}");
					return;
				}
			}

			// 8) Глобал — не заменяем
			if (CollectedUnitGlobals.Contains(idName))
			{
				Log($"  -> Global: not replaced");
				return;
			}

			// 9) Всё остальное (типы, неизвестное) — не заменяем
			Log($"  -> Not a member of {ClassName?.name ?? "?"}: not replaced");
		}

		public override void visit(dot_node dn)
		{
			ProcessNode(dn.left);
			if (dn.right.GetType() != typeof(ident))
				ProcessNode(dn.right);
		}
	}
}