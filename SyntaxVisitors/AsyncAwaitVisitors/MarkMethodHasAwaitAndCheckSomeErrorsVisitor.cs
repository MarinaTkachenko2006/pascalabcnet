// Copyright (c) Ivan Bondarev, Stanislav Mikhalkovich (for details please see \doc\copyright.txt)
// This code is distributed under the GNU LGPL (for details please see \doc\license.txt)
using System;
using System.Collections.Generic;
using System.Linq;

using PascalABCCompiler;
using PascalABCCompiler.SyntaxTree;
using PascalABCCompiler.Errors;

namespace SyntaxVisitors
{
    /// <summary>
    /// Проверяет, что await встречается только там, где это разрешено,
    /// и помечает procedure_header.IsAsync (если грамматика не выставила флаг).
    /// </summary>
    public class MarkMethodHasAwaitAndCheckSomeErrorsVisitor : WalkingVisitorNew
    {
        private bool HasAwaits = false;
        private procedure_header CurrentHeader = null;
        private readonly Stack<procedure_header> MethodsStack = new Stack<procedure_header>();
        private readonly Stack<procedure_definition> ProcDefsStack = new Stack<procedure_definition>();

        public static MarkMethodHasAwaitAndCheckSomeErrorsVisitor New
        {
            get { return new MarkMethodHasAwaitAndCheckSomeErrorsVisitor(); }
        }

        // ---------------------------------------------------------------
        // Лямбды: await внутри лямбды запрещён (аналог LAMBDA_EXPRESSIONS_CANNOT_CONTAIN_YIELD)
        // ---------------------------------------------------------------
        public override void visit(function_lambda_definition ld)
        {
            if (ld.DescendantNodes().OfType<await_expr>().Any())
            {
                throw new SyntaxVisitorError("LAMBDA_EXPRESSIONS_CANNOT_CONTAIN_AWAIT", ld.source_context);
            }

            // Внутрь лямбды не заходим — как и для yield: достаточно факта наличия await внутри
        }

        // ---------------------------------------------------------------
        // with: await внутри with запрещён
        // ---------------------------------------------------------------
        public override void visit(with_statement ws)
        {
            if (ws.DescendantNodes().OfType<await_expr>().Any())
            {
                throw new SyntaxVisitorError("AWAITS_INSIDE_WITH_ARE_ILLEGAL", ws.source_context);
            }
            base.visit(ws);
        }

        // ---------------------------------------------------------------
        // procedure_definition: вход/выход из подпрограммы, проверки по аналогии с yield
        // ---------------------------------------------------------------
        public override void visit(procedure_definition pd)
        {
            ProcDefsStack.Push(pd);
            MethodsStack.Push(pd.proc_header);

            var savedHasAwaits = HasAwaits;
            var savedHeader = CurrentHeader;

            HasAwaits = false;
            CurrentHeader = pd.proc_header;

            base.visit(pd);

            // Если встретили await, но подпрограмма не помечена async — ошибка
            if (HasAwaits && (pd.proc_header == null || !pd.proc_header.IsAsync))
            {
                throw new SyntaxVisitorError("AWAIT_ONLY_IN_ASYNC", pd.proc_header != null
                    ? pd.proc_header.source_context
                    : pd.source_context);
            }

            // Если async, но нет await — предупреждение (можно убрать, если не нужно)
            // if (pd.proc_header != null && pd.proc_header.IsAsync && !HasAwaits)
            //     AddWarning("ASYNC_WITHOUT_AWAIT", pd.proc_header.source_context);

            if (HasAwaits)
            {
                // await нельзя внутри try/except/finally (пока не поддерживается кодогенерацией)
                if (HasStatementWithBarrierVisitor<try_stmt, function_lambda_definition>.Has(pd))
                {
                    throw new SyntaxVisitorError("ASYNC_METHODS_CANNOT_CONTAIN_TRY_EXCEPT_FINALLY", pd.source_context);
                }

                // await нельзя внутри lock
                if (HasStatementWithBarrierVisitor<lock_stmt, function_lambda_definition>.Has(pd))
                {
                    throw new SyntaxVisitorError("ASYNC_METHODS_CANNOT_CONTAIN_LOCK", pd.source_context);
                }

                // Нельзя, чтобы async-метод содержал вложенные подпрограммы (аналог
                // FUNCTIONS_WITH_YIELDS_CANNOT_CONTAIN_NESTED_SUBROUTINES):
                // вложенные подпрограммы не должны содержать await, а если содержат — это ошибка,
                // которую поймает их собственный visit(procedure_definition) (там HasAwaits будет true,
                // а IsAsync — false, если явно не помечены async; но если помечены — тоже плохо,
                // т.к. вложенные async-функции внутри async-метода пока не поддерживаются).
                var innerPds = pd.DescendantNodes().OfType<procedure_definition>();
                if (innerPds.Any(npd => npd.proc_header != null && npd.proc_header.IsAsync))
                {
                    throw new SyntaxVisitorError("ASYNC_METHODS_CANNOT_CONTAIN_NESTED_ASYNC_SUBROUTINES", pd.source_context);
                }
            }

            HasAwaits = savedHasAwaits;
            CurrentHeader = savedHeader;

            MethodsStack.Pop();
            ProcDefsStack.Pop();
        }

        // ---------------------------------------------------------------
        // await_expr: центральная проверка
        // ---------------------------------------------------------------
        public override void visit(await_expr ae)
        {
            // await вне подпрограммы — ошибка
            if (MethodsStack.Count == 0 || CurrentHeader == null)
            {
                throw new SyntaxVisitorError("AWAIT_ONLY_IN_ASYNC", ae.source_context);
            }

            // await в не-async подпрограмме — ошибка
            if (!CurrentHeader.IsAsync)
            {
                throw new SyntaxVisitorError("AWAIT_ONLY_IN_ASYNC", ae.source_context);
            }

            HasAwaits = true;

            base.visit(ae);
        }

        // ---------------------------------------------------------------
        // await в левой части присваивания — запрещён
        // ---------------------------------------------------------------
        public override void visit(assign a)
        {
            if (a.to is await_expr)
            {
                throw new SyntaxVisitorError("AWAIT_CANNOT_BE_ASSIGNED_TO", a.to.source_context);
            }
            base.visit(a);
        }

        public override void visit(assign_var_tuple a)
        {
            // await в LHS кортежного присваивания невозможен синтаксически (idents — ident_list),
            // но на всякий случай — проверка на будущее
            base.visit(a);
        }

        public override void visit(assign_tuple a)
        {
            if (a.vars != null && a.vars.variables.Any(v => v is await_expr))
            {
                throw new SyntaxVisitorError("AWAIT_CANNOT_BE_ASSIGNED_TO", a.source_context);
            }
            base.visit(a);
        }

        public override void visit(var_def_statement vd)
        {
            // await в инициализаторе var-описания — нормально,
            // но если vd.inital_value — await_expr, а мы не в async — ошибку поймает visit(await_expr)
            base.visit(vd);
        }
    }
}