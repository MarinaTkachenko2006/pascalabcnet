// Copyright (c) Ivan Bondarev, Stanislav Mikhalkovich (for details please see \doc\copyright.txt)
// This code is distributed under the GNU LGPL (for details please see \doc\license.txt)
using System;
using System.Collections.Generic;
using PascalABCCompiler.SyntaxTree;

namespace SyntaxVisitors
{
    /// <summary>
    /// Собирает имена ВСЕХ членов класса C1 и его предков (в том же модуле),
    /// разделяя на instance- и static-множества.
    /// Нужно для ReplaceCapturedVariablesForAsyncVisitor: только классификация
    /// (static/instance), без типа/инициализатора/где объявлено.
    ///
    /// Предки из других модулей (uses) пока не обрабатываются — если имя
    /// не попадёт ни в одно множество, семантика выдаст ошибку.
    /// </summary>
    internal class CollectAllClassMembersVisitor : WalkingVisitorNew
    {
        private readonly compilation_unit _cu;
        private readonly HashSet<string> _visitedClasses = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        public readonly HashSet<string> InstanceMembers = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        public readonly HashSet<string> StaticMembers = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        public CollectAllClassMembersVisitor(compilation_unit cu)
        {
            _cu = cu;
        }

        /// <summary>
        /// Собрать члены для класса className (class_definition cd) и всех его предков.
        /// </summary>
        public void CollectForClass(string className, class_definition cd)
        {
            if (cd == null || string.IsNullOrEmpty(className)) return;
            if (!_visitedClasses.Add(className.ToLower())) return;

            // 1) собственные члены
            CollectOwnMembers(cd);

            // 2) предки
            if (cd.class_parents != null)
            {
				for (int i = 0; i < cd.class_parents.Count; i++)
				{
					var parentRef = cd.class_parents[i];
					if (parentRef == null) continue;

					var parentName = ExtractSimpleName(parentRef);
					if (parentName == null) continue;

					var parentCd = FindClassDefinitionInCompilationUnit(parentName);
					if (parentCd != null)
						CollectForClass(parentName, parentCd);
					else
					{
						System.IO.File.AppendAllText(@"C:\temp\async_log.txt",
							$"[CollectAll] ancestor '{parentName}' not found in compilation unit\n");
					}
				}
			}
        }

        // ---------------------------------------------------------
        // Собственные члены class_definition
        // ---------------------------------------------------------
        private void CollectOwnMembers(class_definition cd)
        {
            if (cd.body == null) return;

            foreach (var section in cd.body.class_def_blocks)
            {
                if (section?.members == null) continue;
                foreach (var member in section.members)
                {
                    // Поля (var_def_statement)
                    if (member is var_def_statement vds && vds.vars != null)
                    {
                        var target = vds.var_attr == definition_attribute.Static
                            ? StaticMembers
                            : InstanceMembers;
                        foreach (var id in vds.vars.idents)
                            target.Add(id.name);
                        continue;
                    }

                    // Методы (реализация)
                    if (member is procedure_definition pd)
                    {
                        var name = pd.proc_header?.name?.meth_name?.name;
                        if (name == null) continue;
                        var target = pd.proc_header.class_keyword
                            ? StaticMembers
                            : InstanceMembers;
                        target.Add(name);
                        continue;
                    }

                    // Методы (forward/заголовок)
                    if (member is procedure_header ph)
                    {
                        var name = ph.name?.meth_name?.name;
                        if (name == null) continue;
                        var target = ph.class_keyword
                            ? StaticMembers
                            : InstanceMembers;
                        target.Add(name);
                        continue;
                    }

                    // Свойства (simple_property) — пока считаем instance
                    // (в текущей версии AST нет прямого признака static у свойства;
                    //  если появится — обработать здесь)
                    if (member is simple_property sp)
                    {
                        var name = sp.property_name?.name;
                        if (name != null)
                            InstanceMembers.Add(name);
                        continue;
                    }
                }
            }
        }

        // ---------------------------------------------------------
        // Утилиты
        // ---------------------------------------------------------
        private static string ExtractSimpleName(syntax_tree_node parentRef)
        {
            // parentRef может быть named_type_reference (Base1) или
            // template_type_reference (Base1<T>) — в class_parents обычно named_type_reference_list
            if (parentRef is named_type_reference ntr && ntr.names.Count > 0)
                return ntr.names[ntr.names.Count - 1].name;
            if (parentRef is template_type_reference ttr && ttr.name.names.Count > 0)
                return ttr.name.names[ttr.name.names.Count - 1].name;
            return null;
        }

        private class_definition FindClassDefinitionInCompilationUnit(string name)
        {
            var finder = new ClassDefFinder(name);
            _cu.visit(finder);
            return finder.Found;
        }

        private class ClassDefFinder : WalkingVisitorNew
        {
            private readonly string _name;
            public class_definition Found { get; private set; }

            public ClassDefFinder(string name) { _name = name; }

            public override void visit(class_definition cd)
            {
                if (Found != null) return;
                var td = cd.Parent as type_declaration;
                if (td?.type_name?.name?.ToLower() == _name.ToLower())
                {
                    Found = cd;
                    return;
                }
                base.visit(cd);
            }
        }
    }
}