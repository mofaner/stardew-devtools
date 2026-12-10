using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace SdvKb.Validation
{
    /// <summary>
    /// 基于 Roslyn C# AST 的 MonoGame / SMAPI 图形渲染静态体检器（`sdv-dev check` 编译前拦截）。
    ///
    /// 【当初为什么要写这个功能】：
    /// 在制作光影、水面反射、粒子特效与自定义 UI 模组时，单纯的 C# 语法编译和 Harmony 签名检查抓不到 MonoGame / SMAPI
    /// 渲染状态机层面的典型大坑，以往只能等进游戏刷红字或肉眼发现画面泛白/显存暴涨后回头排查：
    ///   1. `e.SpriteBatch.Begin()` 重复调用必崩（ERROR）：SMAPI 的 `Display.Rendered*` / `Rendering*` 事件触发时，
    ///      `Game1.spriteBatch` 内部已经处于活跃的 `Begin()` 状态；模组若未先 `End()` 就直接调 `Begin()`，当场抛
    ///      `InvalidOperationException` 刷屏报错；同理若 `End()` 了却没在退出前恢复 `Begin()`，原版后续收尾也会崩。
    ///   2. 渲染/帧循环内每帧 `new Texture2D` / `new RenderTarget2D` / `new Effect`（ERROR / WARN）：
    ///      在未加空值/尺寸缓存守卫（如 `if (_rt == null || _rt.Width != w)` 或 `??=`）的情况下，每帧分配非托管 GPU
    ///      资源会导致严重的显存泄漏与驱动卡顿。
    ///   3. 离屏 `SetRenderTarget` 未还原 &amp; 非预乘 Alpha `new Color(r, g, b, alpha)` 混用泛白（WARN）：
    ///      切到自定义离屏 `RenderTarget2D` 后若未通过 `SetRenderTargets` / `SetRenderTarget(null)` 还原会导致全屏黑屏或错位；
    ///      而程序化贴图或 `Draw` 染色使用 4 参数 `new Color(r, g, b, a)`（非预乘）搭配默认预乘 `BlendState.AlphaBlend`
    ///      会导致半透明边缘泛灰白。
    /// </summary>
    public static class RenderingAstAnalyzer
    {
        // SMAPI 所有在活跃 SpriteBatch.Begin 块内部触发的 Display 渲染事件名
        private static readonly HashSet<string> ActiveBatchDisplayEvents = new HashSet<string>(StringComparer.Ordinal)
        {
            "Rendered", "RenderedWorld", "RenderedActiveMenu", "RenderedHud", "RenderedStep",
            "Rendering", "RenderingWorld", "RenderingActiveMenu", "RenderingHud", "RenderingStep"
        };

        // 对应的 SMAPI EventArgs 参数类型名（即使事件通过委托包装注册，也能直接靠参数类型精准识别渲染回调）
        private static readonly HashSet<string> ActiveBatchEventArgTypes = new HashSet<string>(StringComparer.Ordinal)
        {
            "RenderedEventArgs", "RenderedWorldEventArgs", "RenderedActiveMenuEventArgs", "RenderedHudEventArgs", "RenderedStepEventArgs",
            "RenderingEventArgs", "RenderingWorldEventArgs", "RenderingActiveMenuEventArgs", "RenderingHudEventArgs", "RenderingStepEventArgs"
        };

        private static readonly HashSet<string> PerFrameTickEvents = new HashSet<string>(StringComparer.Ordinal)
        {
            "UpdateTicked", "UpdateTicking"
        };

        private static readonly HashSet<string> PerFrameTickEventArgTypes = new HashSet<string>(StringComparer.Ordinal)
        {
            "UpdateTickedEventArgs", "UpdateTickingEventArgs"
        };

        private static readonly HashSet<string> HeavyGpuResourceTypes = new HashSet<string>(StringComparer.Ordinal)
        {
            "Texture2D", "RenderTarget2D", "Effect", "BasicEffect", "AlphaTestEffect", "SpriteBatch"
        };

        private static readonly HashSet<string> StateObjectTypes = new HashSet<string>(StringComparer.Ordinal)
        {
            "BlendState", "SamplerState", "DepthStencilState", "RasterizerState"
        };

        public static void AnalyzeModRenderingPatterns(string modDir, string[] csFiles, List<ValidationIssue> issues)
        {
            if (csFiles == null || csFiles.Length == 0)
                return;
            AnalyzeModRenderingPatterns(CSharpModAnalyzer.ParseCSharpFilesParallel(modDir, csFiles), issues);
        }

        internal static void AnalyzeModRenderingPatterns(List<ParsedCSharpFile> preParsedFiles, List<ValidationIssue> issues)
        {
            if (preParsedFiles == null || preParsedFiles.Count == 0)
                return;

            var parsedFiles = new List<(string RelPath, SyntaxTree Tree, CompilationUnitSyntax Root, string RawText)>(preParsedFiles.Count);

            // 第一遍：直接复用共享已解析 AST，收集通过 `Display.Rendered* += Handler` 或 `GameLoop.UpdateTicked += Handler` 注册的方法名
            var activeBatchHandlerNames = new HashSet<string>(StringComparer.Ordinal);
            var perFrameHandlerNames = new HashSet<string>(StringComparer.Ordinal);
            bool projectUsesNonPremultiplied = false;

            foreach (var pf in preParsedFiles)
            {
                string text = pf.RawText;
                if (text.Contains("NonPremultiplied", StringComparison.Ordinal))
                    projectUsesNonPremultiplied = true;

                string rel = pf.RelPath;
                var tree = pf.Tree;
                var cu = pf.Root;
                parsedFiles.Add((rel, tree, cu, text));

                foreach (var assign in cu.DescendantNodes().OfType<AssignmentExpressionSyntax>())
                {
                    if (!assign.IsKind(SyntaxKind.AddAssignmentExpression))
                        continue;

                    string? eventMember = TryExtractLastMemberName(assign.Left);
                    if (string.IsNullOrEmpty(eventMember))
                        continue;

                    bool isDisplayBatch = ActiveBatchDisplayEvents.Contains(eventMember!);
                    bool isTick = PerFrameTickEvents.Contains(eventMember!);
                    if (!isDisplayBatch && !isTick)
                        continue;

                    // 右侧是方法组（如 `+= OnRenderedWorld` 或 `+= this.OnRenderedWorld`）
                    string? targetMethod = TryExtractLastMemberName(assign.Right);
                    if (!string.IsNullOrEmpty(targetMethod))
                    {
                        if (isDisplayBatch)
                        {
                            activeBatchHandlerNames.Add(targetMethod!);
                            perFrameHandlerNames.Add(targetMethod!);
                        }
                        if (isTick)
                        {
                            perFrameHandlerNames.Add(targetMethod!);
                        }
                    }

                    // 右侧如果是内联 Lambda（如 `Display.RenderedWorld += (s, e) => { ... }`），直接检查该 Lambda 体！
                    if (assign.Right is LambdaExpressionSyntax lambda)
                    {
                        string? evArgParam = TryGetSecondLambdaParamName(lambda);
                        if (isDisplayBatch)
                        {
                            CheckActiveSpriteBatchMisuse(lambda, evArgParam, rel, $"lambda({eventMember})", issues);
                            CheckRenderLoopExpensiveCalls(lambda, rel, $"lambda({eventMember})", issues);
                            CheckSplitScreenBackBufferMisuse(lambda, rel, $"lambda({eventMember})", issues);
                        }
                        CheckPerFrameGpuAllocations(lambda, rel, $"lambda({eventMember})", issues);
                    }
                }
            }

            // 跨文件（含 partial class 多文件拆分）构建本工程方法级 SetRenderTarget 还原覆盖图：
            // 【当初为什么要升级为跨文件 Call-Graph 检查】：
            // 大型光影模组常把外层 `ExecuteHlslPostProcessing`（含完整 `try { ... } finally { gd.SetRenderTargets(prevTargets); }`）
            // 与内部的私有 Pass 方法（如 `RenderBloomPass`、`RenderShadowPass`）拆在不同 `partial` `.cs` 文件里；
            // 旧版只看单文件 `CompilationUnitSyntax`，导致子文件里的私有方法被误报 5 次未还原警告。
            var restoringOrWrappedMethods = ComputeCrossFileRenderTargetProtectedMethods(parsedFiles);

            // 跨 partial class / 多文件构建从 Display.Rendering* / Rendered*（及 Draw 方法）无条件每帧可达的渲染热路径方法集合
            var renderHotPathMethods = ComputeCrossFileRenderHotPathMethods(parsedFiles, activeBatchHandlerNames);

            // 第二遍：逐文件逐方法执行 4 类渲染与热路径性能规则检查
            foreach (var (rel, _, cu, fileText) in parsedFiles)
            {
                bool fileMentionsNonPremultiplied = fileText.Contains("NonPremultiplied", StringComparison.Ordinal);

                foreach (var method in cu.DescendantNodes().OfType<MethodDeclarationSyntax>())
                {
                    if (method.Body == null && method.ExpressionBody == null)
                        continue;

                    string mName = method.Identifier.ValueText;
                    bool isActiveBatchMethod = activeBatchHandlerNames.Contains(mName) || HasParameterTypeIn(method, ActiveBatchEventArgTypes, out _);
                    HasParameterTypeIn(method, ActiveBatchEventArgTypes, out string? eventArgsParamName);

                    bool isRenderHotMethod = isActiveBatchMethod || renderHotPathMethods.Contains(mName) || IsLikelyDrawMethod(method);
                    bool isPerFrameMethod = isRenderHotMethod
                        || perFrameHandlerNames.Contains(mName)
                        || HasParameterTypeIn(method, PerFrameTickEventArgTypes, out _);

                    // 规则 1：SMAPI Display.Rendered* / Rendering* 内重复 SpriteBatch.Begin 或未闭合恢复
                    if (isActiveBatchMethod)
                    {
                        CheckActiveSpriteBatchMisuse(method, eventArgsParamName, rel, mName, issues);
                    }

                    // 规则 2：渲染/Tick 高频回调内无缓存守卫的每帧 GPU 资源分配
                    if (isPerFrameMethod)
                    {
                        CheckPerFrameGpuAllocations(method, rel, mName, issues);
                    }

                    // 规则 3a：离屏 GraphicsDevice.SetRenderTarget(...) 未在同方法、辅助方法或跨文件外层调用方 finally 中还原
                    CheckUnrestoredRenderTarget(method, cu, rel, mName, restoringOrWrappedMethods, issues);

                    // 规则 3b：非预乘 `new Color(r, g, b, alpha)` 搭配默认预乘 AlphaBlend 泛白警告
                    if (!fileMentionsNonPremultiplied && !projectUsesNonPremultiplied)
                    {
                        CheckNonPremultipliedColorHazard(method, rel, mName, issues);
                    }

                    // 规则 4 & 5：渲染热路径循环内无缓存高频调用 + 分屏 `BackBufferWidth/Height` 误用检测
                    if (isRenderHotMethod)
                    {
                        CheckRenderLoopExpensiveCalls(method, rel, mName, issues);
                        CheckSplitScreenBackBufferMisuse(method, rel, mName, issues);
                    }
                }
            }
        }

        private static void CheckActiveSpriteBatchMisuse(
            SyntaxNode scopeNode,
            string? eventArgsParamName,
            string relFile,
            string memberLabel,
            List<ValidationIssue> issues)
        {
            // 按语法树出现顺序扫描对共享批次（`e.SpriteBatch` 或 `Game1.spriteBatch`）的 Begin / End 调用；
            // 注意排除方法内部自建的局部 `using var sb = new SpriteBatch(gd); sb.Begin(...)`！
            int sharedBatchDepth = 1; // 进入 SMAPI Display 渲染事件时，共享 SpriteBatch 已经处于 Begin (depth = 1) 状态
            bool reportedDoubleBegin = false;
            SyntaxNode? firstCallSite = null;

            foreach (var inv in scopeNode.DescendantNodes().OfType<InvocationExpressionSyntax>())
            {
                if (inv.Expression is not MemberAccessExpressionSyntax ma)
                    continue;

                string callName = ma.Name.Identifier.ValueText;
                if (callName != "Begin" && callName != "End")
                    continue;

                if (!IsSharedSmapiSpriteBatchExpr(ma.Expression, eventArgsParamName))
                    continue;

                firstCallSite ??= inv;
                if (callName == "Begin")
                {
                    if (sharedBatchDepth >= 1 && !reportedDoubleBegin)
                    {
                        reportedDoubleBegin = true;
                        int line = GetLineNumber(inv);
                        issues.Add(new ValidationIssue
                        {
                            Severity = "ERROR",
                            File = $"{relFile}:{line}",
                            Message = $"SMAPI rendering crash in `{memberLabel}`: `{ma.Expression}.Begin(...)` is called while SMAPI's shared `SpriteBatch` is already active! Call `{ma.Expression}.End()` before starting a custom `Begin(...)` pass, and call `Begin(...)` again before returning."
                        });
                    }
                    sharedBatchDepth = 1;
                }
                else if (callName == "End")
                {
                    sharedBatchDepth = Math.Max(0, sharedBatchDepth - 1);
                }
            }

            // 如果回调里调了 e.SpriteBatch.End() 切批次，但退出前忘记调回 Begin()，SMAPI 事件结束收尾调 End() 时同样必崩！
            if (!reportedDoubleBegin && firstCallSite != null && sharedBatchDepth == 0)
            {
                int line = GetLineNumber(firstCallSite);
                issues.Add(new ValidationIssue
                {
                    Severity = "WARN",
                    File = $"{relFile}:{line}",
                    Message = $"Unbalanced shared `SpriteBatch` state in `{memberLabel}`: `End()` was called on SMAPI's `SpriteBatch` without restoring an active `Begin(...)` before returning (vanilla/SMAPI post-render `End()` may throw `InvalidOperationException`)."
                });
            }
        }

        private static bool IsSharedSmapiSpriteBatchExpr(ExpressionSyntax expr, string? eventArgsParamName)
        {
            string raw = expr.ToString().Replace(" ", "");
            if (raw.EndsWith(".SpriteBatch", StringComparison.Ordinal) ||
                raw.Equals("Game1.spriteBatch", StringComparison.Ordinal) ||
                raw.EndsWith(".Game1.spriteBatch", StringComparison.Ordinal))
            {
                return true;
            }

            if (!string.IsNullOrEmpty(eventArgsParamName) &&
                raw.Equals(eventArgsParamName + ".SpriteBatch", StringComparison.Ordinal))
            {
                return true;
            }

            return false;
        }

        private static void CheckPerFrameGpuAllocations(
            SyntaxNode scopeNode,
            string relFile,
            string memberLabel,
            List<ValidationIssue> issues)
        {
            foreach (var creation in scopeNode.DescendantNodes().OfType<ObjectCreationExpressionSyntax>())
            {
                // 跳过嵌套局部函数或延迟执行的非立即回调（避免误报注册闭包）
                if (IsInsideNestedLambdaOrLocalFunction(creation, scopeNode))
                    continue;

                string typeName = ExtractSimpleTypeName(creation.Type);
                bool isHeavyGpu = HeavyGpuResourceTypes.Contains(typeName);
                bool isStateObj = !isHeavyGpu && StateObjectTypes.Contains(typeName);
                if (!isHeavyGpu && !isStateObj)
                    continue;

                // 排除合法的懒加载 / 分辨率变化重建模式：
                //   `_rt ??= new RenderTarget2D(...)`
                //   `if (_rt == null || _rt.IsDisposed || _rt.Width != w) { _rt = new RenderTarget2D(...); }`
                if (IsGuardedLazyFieldCache(creation, scopeNode))
                    continue;

                int line = GetLineNumber(creation);
                if (isHeavyGpu)
                {
                    issues.Add(new ValidationIssue
                    {
                        Severity = "ERROR",
                        File = $"{relFile}:{line}",
                        Message = $"Per-frame GPU resource leak/stall in `{memberLabel}`: `new {typeName}(...)` is allocated inside a render/tick callback without a field cache guard (`if (_cached == null || _cached.IsDisposed)`). Cache `{typeName}` in an instance field and reuse it across frames."
                    });
                }
                else
                {
                    issues.Add(new ValidationIssue
                    {
                        Severity = "WARN",
                        File = $"{relFile}:{line}",
                        Message = $"Per-frame graphics state allocation in `{memberLabel}`: `new {typeName}(...)` runs every frame. Cache custom `{typeName}` in a `static readonly` or instance field."
                    });
                }
            }
        }

        private static bool IsGuardedLazyFieldCache(ObjectCreationExpressionSyntax creation, SyntaxNode methodScope)
        {
            // Case 1: 空合并赋值 `_tex ??= new Texture2D(...)`
            var parentAssign = creation.Ancestors().TakeWhile(n => n != methodScope).OfType<AssignmentExpressionSyntax>().FirstOrDefault();
            if (parentAssign != null && parentAssign.IsKind(SyntaxKind.CoalesceAssignmentExpression))
                return true;

            // Case 2: 提前 `return` 守卫子句模式（现代 C# 高频写法）：
            //   `if (_w == w && _h == h && _rt is { IsDisposed: false }) return;`
            //   `if (_rt != null && !_rt.IsDisposed && _rt.Width == w && _rt.Height == h) return _rt;`
            if (HasPrecedingEarlyReturnCacheGuard(creation, methodScope))
                return true;

            // Case 3: 先检查尺寸变化 + Dispose 旧实例再重建的 `EnsureSize` 窗口缩放缓存复用模式：
            //   `if (_rt != null && (_rt.Width != w || _rt.Height != h)) { _rt.Dispose(); _rt = null; } if (_rt == null) _rt = new RenderTarget2D(...);`
            //   或 `EnsureRenderTarget(ref _rt, w, h)` 内部检查 Width/Height 变化、调用 Dispose/释放辅助函数后重建
            if (IsEnsureSizeDisposeAndRecreatePattern(creation, methodScope))
                return true;

            // Case 4: 赋值给纯临时局部变量（`var rt = new RenderTarget2D(...)` 或 `using var tex = new Texture2D(...)`）且未回写缓存字段/字典
            var localVarDecl = creation.Ancestors().TakeWhile(n => n != methodScope).OfType<LocalDeclarationStatementSyntax>().FirstOrDefault();
            if (localVarDecl != null)
            {
                // 若处于缓存未命中分支（如 `if (!cache.TryGetValue(k, out var tex)) { var created = new Texture2D(...); cache[k] = created; }`）则放行
                foreach (var ifStmt in creation.Ancestors().TakeWhile(n => n != methodScope).OfType<IfStatementSyntax>())
                {
                    if (IsCacheMissOrResizeCondition(ifStmt.Condition))
                        return true;
                }
                return false;
            }

            // Case 5: 直接赋值给字段/属性/字典索引/ref 参数，且外层包裹了 `if (... == null || ... IsDisposed || ... Width != ...)` 守卫
            foreach (var ifStmt in creation.Ancestors().TakeWhile(n => n != methodScope).OfType<IfStatementSyntax>())
            {
                if (IsCacheMissOrResizeCondition(ifStmt.Condition))
                    return true;
            }

            return false;
        }

        private static bool IsCacheMissOrResizeCondition(ExpressionSyntax condition)
        {
            string cond = condition.ToString();
            return cond.Contains("null", StringComparison.Ordinal) ||
                   cond.Contains("IsDisposed", StringComparison.Ordinal) ||
                   cond.Contains("Width", StringComparison.Ordinal) ||
                   cond.Contains("Height", StringComparison.Ordinal) ||
                   cond.Contains("Bounds", StringComparison.Ordinal) ||
                   cond.Contains("Size", StringComparison.OrdinalIgnoreCase) ||
                   cond.Contains("TryGetValue", StringComparison.Ordinal) ||
                   cond.Contains("ContainsKey", StringComparison.Ordinal) ||
                   cond.Contains("!", StringComparison.Ordinal);
        }

        /// <summary>
        /// 识别同一代码块（或外层块）中排在当前 `new RenderTarget2D/Texture2D` 之前的提前 `return` 缓存命中守卫：
        /// 例如 `if (w == _lastW && h == _lastH && _rt is { IsDisposed: false }) return;`
        /// 或 `if (_rt is not null && !_rt.IsDisposed) return;`。
        /// </summary>
        private static bool HasPrecedingEarlyReturnCacheGuard(ObjectCreationExpressionSyntax creation, SyntaxNode methodScope)
        {
            for (SyntaxNode? cur = creation; cur != null && cur != methodScope; cur = cur.Parent)
            {
                if (cur.Parent is not BlockSyntax block)
                    continue;

                foreach (var stmt in block.Statements)
                {
                    // 只检查排在当前语句前面的同级先驱语句
                    if (stmt == cur || stmt.SpanStart >= cur.SpanStart)
                        break;

                    if (stmt is not IfStatementSyntax ifStmt || ifStmt.Else != null)
                        continue;

                    if (!BranchAlwaysExitsMethod(ifStmt.Statement))
                        continue;

                    if (ConditionChecksCachedResourceHit(ifStmt.Condition))
                        return true;
                }
            }

            return false;
        }

        private static bool BranchAlwaysExitsMethod(StatementSyntax stmt)
        {
            if (stmt is ReturnStatementSyntax || stmt is ThrowStatementSyntax)
                return true;
            if (stmt is BlockSyntax b && b.Statements.Count > 0)
            {
                var last = b.Statements[b.Statements.Count - 1];
                return last is ReturnStatementSyntax || last is ThrowStatementSyntax;
            }
            return false;
        }

        private static bool ConditionChecksCachedResourceHit(ExpressionSyntax condition)
        {
            // 支持现代 C# 属性模式 / 非空模式：`Field is { IsDisposed: false }`、`Field is not null`、`Field is RenderTarget2D { ... }`
            if (condition.DescendantNodesAndSelf().OfType<IsPatternExpressionSyntax>().Any())
                return true;

            string cond = condition.ToString();
            return cond.Contains("IsDisposed", StringComparison.Ordinal) ||
                   cond.Contains("!= null", StringComparison.Ordinal) ||
                   cond.Contains("Width", StringComparison.Ordinal) ||
                   cond.Contains("Height", StringComparison.Ordinal) ||
                   cond.Contains("TryGetValue", StringComparison.Ordinal) ||
                   cond.Contains("ContainsKey", StringComparison.Ordinal);
        }

        /// <summary>
        /// 识别窗口缩放/分辨率变化时标准的 `EnsureSize` 模式：
        /// 方法内既检查了尺寸变化（`Width` / `Height` / `Size` / `Viewport`），又在重建前执行了释放旧实例逻辑（`Dispose` / `Release` / `Clear`），
        /// 且新分配的实例被回写到缓存字段/属性/`ref` 参数或作为 `Ensure*`/`GetOrCreate*` 返回值（而非用完即丢的纯临时对象）。
        /// </summary>
        private static bool IsEnsureSizeDisposeAndRecreatePattern(ObjectCreationExpressionSyntax creation, SyntaxNode methodScope)
        {
            // 确保该对象不是悬空未保存的孤立局部临时变量（若赋给了局部变量，后续必须有回写到字段/属性/数组/return）
            var localDecl = creation.Ancestors().TakeWhile(n => n != methodScope).OfType<LocalDeclarationStatementSyntax>().FirstOrDefault();
            if (localDecl != null)
            {
                var varId = localDecl.Declaration.Variables.FirstOrDefault()?.Identifier.ValueText;
                if (string.IsNullOrEmpty(varId) || !LocalVariableEscapesToCacheOrReturn(varId!, localDecl.Span.End, methodScope))
                    return false;
            }

            bool checksDimensions = false;
            bool disposesPriorBeforeCreate = false;

            foreach (var tokenOrNode in methodScope.DescendantNodes())
            {
                if (tokenOrNode is IdentifierNameSyntax id)
                {
                    string name = id.Identifier.ValueText;
                    if (name.Equals("Width", StringComparison.Ordinal) ||
                        name.Equals("Height", StringComparison.Ordinal) ||
                        name.IndexOf("Width", StringComparison.OrdinalIgnoreCase) >= 0 ||
                        name.IndexOf("Height", StringComparison.OrdinalIgnoreCase) >= 0 ||
                        name.IndexOf("Size", StringComparison.OrdinalIgnoreCase) >= 0)
                    {
                        // 排除仅仅是 `new RenderTarget2D(gd, viewport.Width, viewport.Height)` 构造函数实参本身！
                        bool insideCreationArgsOnly = id.Ancestors().Any(a => a == creation);
                        if (!insideCreationArgsOnly)
                            checksDimensions = true;
                    }
                }
                else if (tokenOrNode is InvocationExpressionSyntax inv && inv.SpanStart < creation.SpanStart)
                {
                    string? called = TryExtractInvokedMethodName(inv);
                    if (!string.IsNullOrEmpty(called) &&
                        (called!.IndexOf("Dispose", StringComparison.OrdinalIgnoreCase) >= 0 ||
                         called.IndexOf("Release", StringComparison.OrdinalIgnoreCase) >= 0))
                    {
                        disposesPriorBeforeCreate = true;
                    }
                }
            }

            return checksDimensions && disposesPriorBeforeCreate;
        }

        private static bool LocalVariableEscapesToCacheOrReturn(string localName, int afterPos, SyntaxNode methodScope)
        {
            foreach (var node in methodScope.DescendantNodes())
            {
                if (node.SpanStart < afterPos)
                    continue;

                if (node is ReturnStatementSyntax ret && ret.Expression != null &&
                    ret.Expression.DescendantNodesAndSelf().OfType<IdentifierNameSyntax>().Any(i => i.Identifier.ValueText == localName))
                {
                    return true;
                }

                if (node is AssignmentExpressionSyntax assign &&
                    assign.Right.DescendantNodesAndSelf().OfType<IdentifierNameSyntax>().Any(i => i.Identifier.ValueText == localName))
                {
                    return true;
                }
            }
            return false;
        }

        private static HashSet<string> ComputeCrossFileRenderTargetProtectedMethods(
            List<(string RelPath, SyntaxTree Tree, CompilationUnitSyntax Root, string RawText)> parsedFiles)
        {
            var directRestorers = new HashSet<string>(StringComparer.Ordinal);
            var calleesByMethod = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);

            foreach (var (_, _, cu, _) in parsedFiles)
            {
                foreach (var m in cu.DescendantNodes().OfType<MethodDeclarationSyntax>())
                {
                    if (m.Body == null && m.ExpressionBody == null)
                        continue;

                    string name = m.Identifier.ValueText;
                    if (!calleesByMethod.TryGetValue(name, out var callees))
                    {
                        callees = new HashSet<string>(StringComparer.Ordinal);
                        calleesByMethod[name] = callees;
                    }

                    foreach (var inv in m.DescendantNodes().OfType<InvocationExpressionSyntax>())
                    {
                        if (IsRenderTargetRestoreInvocation(inv))
                        {
                            directRestorers.Add(name);
                        }

                        string? calledName = TryExtractInvokedMethodName(inv);
                        if (!string.IsNullOrEmpty(calledName) && calledName != name)
                            callees.Add(calledName!);
                    }
                }
            }

            // 1. 向下传递（最多 2 跳）：若方法调用了专门负责还原 RT 的辅助函数（如 `RestoreRenderTargets()`），则该方法自身视为已还原
            var effectiveRestorers = new HashSet<string>(directRestorers, StringComparer.Ordinal);
            for (int pass = 0; pass < 2; pass++)
            {
                foreach (var kv in calleesByMethod)
                {
                    if (kv.Value.Any(c => effectiveRestorers.Contains(c)))
                        effectiveRestorers.Add(kv.Key);
                }
            }

            // 2. 向上包裹保护传递（最多 3 跳）：若外层调度方法自身还原了 RenderTarget（如 `try { PassA(); PassB(); } finally { gd.SetRenderTargets(prev); }`），
            //    则其内部调用的所有跨文件/partial 子步骤方法均处于受保护的离屏生命周期内，不应重复报警！
            var protectedByCaller = new HashSet<string>(effectiveRestorers, StringComparer.Ordinal);
            var frontier = new HashSet<string>(effectiveRestorers, StringComparer.Ordinal);
            for (int depth = 0; depth < 3 && frontier.Count > 0; depth++)
            {
                var nextFrontier = new HashSet<string>(StringComparer.Ordinal);
                foreach (var caller in frontier)
                {
                    if (!calleesByMethod.TryGetValue(caller, out var callees))
                        continue;
                    foreach (var callee in callees)
                    {
                        if (protectedByCaller.Add(callee))
                            nextFrontier.Add(callee);
                    }
                }
                frontier = nextFrontier;
            }

            return protectedByCaller;
        }

        private static bool IsRenderTargetRestoreInvocation(InvocationExpressionSyntax inv)
        {
            if (inv.Expression is not MemberAccessExpressionSyntax ma)
                return false;

            string name = ma.Name.Identifier.ValueText;
            if (name == "SetRenderTargets")
                return true;

            if (name == "SetRenderTarget")
            {
                var args = inv.ArgumentList.Arguments;
                if (args.Count == 1 && args[0].Expression.IsKind(SyntaxKind.NullLiteralExpression))
                    return true;
                if (args.Count >= 1)
                {
                    string argText = args[0].Expression.ToString();
                    if (argText.IndexOf("prev", StringComparison.OrdinalIgnoreCase) >= 0 ||
                        argText.IndexOf("orig", StringComparison.OrdinalIgnoreCase) >= 0 ||
                        argText.IndexOf("old", StringComparison.OrdinalIgnoreCase) >= 0 ||
                        argText.IndexOf("screen", StringComparison.OrdinalIgnoreCase) >= 0)
                    {
                        return true;
                    }
                }
            }
            return false;
        }

        private static string? TryExtractInvokedMethodName(InvocationExpressionSyntax inv)
        {
            return inv.Expression switch
            {
                IdentifierNameSyntax id => id.Identifier.ValueText,
                MemberAccessExpressionSyntax ma => ma.Name.Identifier.ValueText,
                MemberBindingExpressionSyntax mb => mb.Name.Identifier.ValueText,
                _ => null
            };
        }

        private static void CheckUnrestoredRenderTarget(
            MethodDeclarationSyntax method,
            CompilationUnitSyntax cu,
            string relFile,
            string memberLabel,
            HashSet<string> crossFileProtectedMethods,
            List<ValidationIssue> issues)
        {
            InvocationExpressionSyntax? customSetCall = null;
            bool hasRestoreInMethod = false;

            foreach (var inv in method.DescendantNodes().OfType<InvocationExpressionSyntax>())
            {
                if (IsRenderTargetRestoreInvocation(inv))
                {
                    hasRestoreInMethod = true;
                }
                else if (inv.Expression is MemberAccessExpressionSyntax ma &&
                         ma.Name.Identifier.ValueText == "SetRenderTarget" &&
                         inv.ArgumentList.Arguments.Count >= 1)
                {
                    customSetCall ??= inv;
                }
            }

            if (customSetCall != null && !hasRestoreInMethod && !crossFileProtectedMethods.Contains(memberLabel))
            {
                int line = GetLineNumber(customSetCall);
                issues.Add(new ValidationIssue
                {
                    Severity = "WARN",
                    File = $"{relFile}:{line}",
                    Message = $"Offscreen `SetRenderTarget` state leak risk in `{memberLabel}`: `SetRenderTarget(...)` was called without restoring previous targets (`var prev = gd.GetRenderTargets(); try {{ ... }} finally {{ gd.SetRenderTargets(prev); }}`)."
                });
            }
        }

        private static void CheckNonPremultipliedColorHazard(
            MethodDeclarationSyntax method,
            string relFile,
            string memberLabel,
            List<ValidationIssue> issues)
        {
            foreach (var creation in method.DescendantNodes().OfType<ObjectCreationExpressionSyntax>())
            {
                string typeName = ExtractSimpleTypeName(creation.Type);
                if (typeName != "Color")
                    continue;

                var args = creation.ArgumentList?.Arguments;
                if (args == null || args.Value.Count != 4)
                    continue;

                string alphaExpr = args.Value[3].Expression.ToString().Trim();
                // 完全不透明的常量 Alpha (255 / 1f / 1.0f / 1.0 / byte.MaxValue) 在预乘与非预乘下等价，不会泛白
                if (alphaExpr == "255" || alphaExpr == "1f" || alphaExpr == "1.0f" || alphaExpr == "1" ||
                    alphaExpr == "1.0" || alphaExpr == "byte.MaxValue")
                {
                    continue;
                }

                // 全 0 透明黑 `new Color(0, 0, 0, 0)` 也是预乘安全的（RGB 本来就是 0）
                if (args.Value[0].Expression.ToString().Trim() == "0" &&
                    args.Value[1].Expression.ToString().Trim() == "0" &&
                    args.Value[2].Expression.ToString().Trim() == "0")
                {
                    continue;
                }

                // 若 RGB 参数本身已经写成了乘以 alpha 的预乘表达式（如 `new Color(r * a, g * a, b * a, a)`），同样不误报！
                if (args.Value[0].Expression.ToString().Contains("*", StringComparison.Ordinal) &&
                    args.Value[1].Expression.ToString().Contains("*", StringComparison.Ordinal) &&
                    args.Value[2].Expression.ToString().Contains("*", StringComparison.Ordinal))
                {
                    continue;
                }

                int line = GetLineNumber(creation);
                issues.Add(new ValidationIssue
                {
                    Severity = "WARN",
                    File = $"{relFile}:{line}",
                    Message = $"Premultiplied alpha hazard in `{memberLabel}`: 4-arg `new Color(r, g, b, {alphaExpr})` creates non-premultiplied RGB values, which cause washed-out grey/white halos under MonoGame's default `BlendState.AlphaBlend`. Use `Color.FromNonPremultiplied(r, g, b, a)`, `new Color(r, g, b) * opacity`, or `BlendState.NonPremultiplied`."
                });
                break; // 每个方法最多提示一次，避免循环填像素代码刷屏
            }
        }

        private static readonly HashSet<string> ExpensiveMapTileMethods = new HashSet<string>(StringComparer.Ordinal)
        {
            "doesTileHaveProperty",
            "doesTileHavePropertyNoNull",
            "doesEitherTileOrTileIndexPropertyEqual",
            "isTilePassable"
        };

        /// <summary>
        /// 跨 `partial class` 多文件构建从 `Display.Rendering*` / `Rendered*`（或 `Draw(SpriteBatch)`）每帧无条件可达的方法集合（最多向下追踪 4 跳）。
        /// 注意：若调用点位于显式的“脏标记 / 换图重建 / 懒初始化 / 分帧节流” `if` 分支内（如 `if (_cachedLoc != loc || _dirty) RebuildTileCache(loc);`），
        /// 则不将其视为每帧 60 次无缓存热调用，从而消除合法缓存重建辅助函数的误报！
        /// </summary>
        private static HashSet<string> ComputeCrossFileRenderHotPathMethods(
            List<(string RelPath, SyntaxTree Tree, CompilationUnitSyntax Root, string RawText)> parsedFiles,
            HashSet<string> activeBatchHandlerNames)
        {
            var roots = new HashSet<string>(activeBatchHandlerNames, StringComparer.Ordinal);
            var hotCalleesByMethod = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);

            foreach (var (_, _, cu, _) in parsedFiles)
            {
                foreach (var m in cu.DescendantNodes().OfType<MethodDeclarationSyntax>())
                {
                    if (m.Body == null && m.ExpressionBody == null)
                        continue;

                    string name = m.Identifier.ValueText;
                    if (HasParameterTypeIn(m, ActiveBatchEventArgTypes, out _) || IsLikelyDrawMethod(m))
                    {
                        roots.Add(name);
                    }

                    if (!hotCalleesByMethod.TryGetValue(name, out var callees))
                    {
                        callees = new HashSet<string>(StringComparer.Ordinal);
                        hotCalleesByMethod[name] = callees;
                    }

                    foreach (var inv in m.DescendantNodes().OfType<InvocationExpressionSyntax>())
                    {
                        if (IsInsideNestedLambdaOrLocalFunction(inv, m))
                            continue;
                        if (IsGuardedByCacheOrDirtyRebuildCondition(inv, m))
                            continue;

                        string? called = TryExtractInvokedMethodName(inv);
                        if (!string.IsNullOrEmpty(called) && called != name)
                            callees.Add(called!);
                    }
                }
            }

            var reachable = new HashSet<string>(roots, StringComparer.Ordinal);
            var frontier = new HashSet<string>(roots, StringComparer.Ordinal);
            for (int depth = 0; depth < 4 && frontier.Count > 0; depth++)
            {
                var next = new HashSet<string>(StringComparer.Ordinal);
                foreach (var cur in frontier)
                {
                    if (!hotCalleesByMethod.TryGetValue(cur, out var callees))
                        continue;
                    foreach (var c in callees)
                    {
                        if (reachable.Add(c))
                            next.Add(c);
                    }
                }
                frontier = next;
            }

            return reachable;
        }

        /// <summary>
        /// 检测每帧 60 次渲染回调调用链的循环（`for`/`foreach`/`while`/`do`）内是否直接调用了昂贵的地图属性字典查找、
        /// 未缓存的 `Content.Load` 或遍历大集合时的 `ItemRegistry.GetData*`。
        /// </summary>
        private static void CheckRenderLoopExpensiveCalls(
            SyntaxNode scopeNode,
            string relFile,
            string memberLabel,
            List<ValidationIssue> issues)
        {
            var reportedApisInMethod = new HashSet<string>(StringComparer.Ordinal);

            foreach (var inv in scopeNode.DescendantNodes().OfType<InvocationExpressionSyntax>())
            {
                if (!IsInsideLoopWithinScope(inv, scopeNode))
                    continue;

                // 若外层有明确的缓存未命中 / 地图切换 / 脏标记 / Tick 分频守卫，说明是低频缓存构建而非每帧裸跑，不误报！
                if (IsGuardedByCacheOrDirtyRebuildCondition(inv, scopeNode))
                    continue;

                if (TryClassifyExpensiveRenderLoopCall(inv, out string? apiDesc, out string? advice) &&
                    !string.IsNullOrEmpty(apiDesc) &&
                    reportedApisInMethod.Add(apiDesc!))
                {
                    int line = GetLineNumber(inv);
                    issues.Add(new ValidationIssue
                    {
                        Severity = "WARN",
                        File = $"{relFile}:{line}",
                        Message = $"Render hot-path loop hazard in `{memberLabel}`: `{apiDesc}` is called inside a loop on a 60-FPS render path, causing severe CPU frame-time spikes on iGPUs/handhelds. {advice}"
                    });
                }
            }
        }

        private static bool IsInsideLoopWithinScope(SyntaxNode node, SyntaxNode stopAt)
        {
            for (SyntaxNode? cur = node.Parent; cur != null && cur != stopAt; cur = cur.Parent)
            {
                // 若遇到延迟事件委托则停止，但允许识别同步循环体内的代码
                if (cur is AnonymousMethodExpressionSyntax || cur is LocalFunctionStatementSyntax)
                    return false;
                if (cur is LambdaExpressionSyntax)
                {
                    // 若 Lambda 是 `.ForEach(...)` 的参数，本身就是循环；否则不跨未知异步回调误报
                    if (cur.Parent is ArgumentSyntax arg &&
                        arg.Parent?.Parent is InvocationExpressionSyntax outerInv &&
                        TryExtractInvokedMethodName(outerInv) == "ForEach")
                    {
                        return true;
                    }
                    return false;
                }

                if (cur is ForStatementSyntax ||
                    cur is ForEachStatementSyntax ||
                    cur is ForEachVariableStatementSyntax ||
                    cur is WhileStatementSyntax ||
                    cur is DoStatementSyntax)
                {
                    return true;
                }
            }
            return false;
        }

        private static bool IsGuardedByCacheOrDirtyRebuildCondition(SyntaxNode node, SyntaxNode stopAt)
        {
            // 1. 外层包裹的脏标记 / 换图 / 缓存未命中 / 分帧节流 if 块
            foreach (var ifStmt in node.Ancestors().TakeWhile(n => n != stopAt).OfType<IfStatementSyntax>())
            {
                string cond = ifStmt.Condition.ToString();
                if (cond.IndexOf("Dirty", StringComparison.OrdinalIgnoreCase) >= 0 ||
                    cond.IndexOf("Rebuild", StringComparison.OrdinalIgnoreCase) >= 0 ||
                    cond.IndexOf("Cache", StringComparison.OrdinalIgnoreCase) >= 0 ||
                    cond.IndexOf("TryGetValue", StringComparison.Ordinal) >= 0 ||
                    cond.IndexOf("ContainsKey", StringComparison.Ordinal) >= 0 ||
                    cond.IndexOf("IsMultipleOf", StringComparison.Ordinal) >= 0 ||
                    cond.IndexOf("== null", StringComparison.Ordinal) >= 0 ||
                    cond.IndexOf("is null", StringComparison.Ordinal) >= 0)
                {
                    return true;
                }
            }

            // 2. 同方法内排在循环之前的前置提前 return 缓存命中守卫（如 `Ensure*Cached` 常见的：
            //    `if (cache.CachedLoc == locKey && ReferenceEquals(cache.CachedMap, loc.Map)) return;`
            //    或 `if (cache.LastTerrainKey == terrainKey && cache.LastTerrainLocation == loc.NameOrUniqueName) return;`）
            for (SyntaxNode? cur = node; cur != null && cur != stopAt; cur = cur.Parent)
            {
                if (cur.Parent is not BlockSyntax block)
                    continue;

                foreach (var stmt in block.Statements)
                {
                    if (stmt == cur || stmt.SpanStart >= cur.SpanStart)
                        break;

                    if (stmt is not IfStatementSyntax ifStmt || ifStmt.Else != null)
                        continue;

                    if (!BranchAlwaysExitsMethod(ifStmt.Statement))
                        continue;

                    string cond = ifStmt.Condition.ToString();
                    if (cond.IndexOf("Cache", StringComparison.OrdinalIgnoreCase) >= 0 ||
                        cond.IndexOf("Dirty", StringComparison.OrdinalIgnoreCase) >= 0 ||
                        cond.IndexOf("Last", StringComparison.Ordinal) >= 0 ||
                        cond.IndexOf("Built", StringComparison.OrdinalIgnoreCase) >= 0 ||
                        cond.IndexOf("Initialized", StringComparison.OrdinalIgnoreCase) >= 0 ||
                        cond.IndexOf("ReferenceEquals", StringComparison.Ordinal) >= 0 ||
                        cond.IndexOf("TryGetValue", StringComparison.Ordinal) >= 0 ||
                        cond.IndexOf("ContainsKey", StringComparison.Ordinal) >= 0)
                    {
                        return true;
                    }
                }
            }

            return false;
        }

        private static bool TryClassifyExpensiveRenderLoopCall(
            InvocationExpressionSyntax inv,
            out string? apiDesc,
            out string? advice)
        {
            apiDesc = null;
            advice = null;

            string? methodName = TryExtractInvokedMethodName(inv);
            if (string.IsNullOrEmpty(methodName))
                return false;

            // 1. 地图格属性与通行度高频查表：`doesTileHaveProperty*`、`isTilePassable`、`getMapProperty` / `GetMapProperty*` / `TryGetMapProperty*` / `GetTilePropertySplitBySpaces`
            if (ExpensiveMapTileMethods.Contains(methodName!) ||
                methodName!.StartsWith("GetMapProperty", StringComparison.OrdinalIgnoreCase) ||
                methodName.StartsWith("TryGetMapProperty", StringComparison.OrdinalIgnoreCase) ||
                methodName.Equals("HasMapPropertyWithValue", StringComparison.Ordinal) ||
                methodName.Equals("GetTilePropertySplitBySpaces", StringComparison.Ordinal))
            {
                apiDesc = $"GameLocation.{methodName}(...)";
                advice = "Pre-compute and cache tile/map flags in a `bool[,]` / `List<Point>` on `Warped` / `DayStarted` (or when `Game1.currentLocation` changes) instead of querying xTile property dictionaries every frame.";
                return true;
            }

            if (inv.Expression is MemberAccessExpressionSyntax ma)
            {
                string receiver = ma.Expression.ToString().Replace(" ", "");

                // 2. 渲染循环内未缓存的 `Content.Load` / `GameContent.Load` / `ModContent.Load`
                if (methodName == "Load" &&
                    (receiver.EndsWith("GameContent", StringComparison.Ordinal) ||
                     receiver.EndsWith("ModContent", StringComparison.Ordinal) ||
                     receiver.EndsWith(".Content", StringComparison.Ordinal) ||
                     receiver.Equals("Content", StringComparison.Ordinal) ||
                     receiver.Equals("Game1.content", StringComparison.Ordinal) ||
                     receiver.Equals("Game1.temporaryContent", StringComparison.Ordinal)))
                {
                    apiDesc = $"{ma.Expression}.Load(...)";
                    advice = "Cache loaded `Texture2D` / data assets in a field or dictionary (invalidating on `AssetsInvalidated`) instead of calling `Content.Load` inside a per-frame render loop.";
                    return true;
                }

                // 3. 渲染循环内高频调用 `ItemRegistry.GetData*` / `ItemRegistry.Create`
                if (receiver.EndsWith("ItemRegistry", StringComparison.Ordinal) &&
                    (methodName.StartsWith("GetData", StringComparison.Ordinal) || methodName == "Create"))
                {
                    apiDesc = $"ItemRegistry.{methodName}(...)";
                    advice = "Cache resolved `ParsedItemData` / `Texture2D` & sourceRect per `QualifiedItemId` outside the render loop instead of re-parsing item metadata every frame.";
                    return true;
                }
            }

            return false;
        }

        /// <summary>
        /// 规则 5：分屏与多分辨率渲染尺寸误用检测。
        /// 在星露谷本地分屏下，`PresentationParameters.BackBufferWidth/Height` 始终返回**整张主窗口**尺寸，
        /// 而各玩家实际绘制区域是独立切分出的 `Game1.game1.screen` / `Game1.viewport` / `Game1.uiViewport`。
        /// 若渲染热路径直接读取 `BackBufferWidth/Height` 且方法内未感知分屏视口，分屏下会出现 RT/滤镜尺寸错倍、半屏黑边或裁切错位。
        /// </summary>
        private static void CheckSplitScreenBackBufferMisuse(
            SyntaxNode scopeNode,
            string relFile,
            string memberLabel,
            List<ValidationIssue> issues)
        {
            MemberAccessExpressionSyntax? firstHit = null;
            foreach (var ma in scopeNode.DescendantNodes().OfType<MemberAccessExpressionSyntax>())
            {
                string prop = ma.Name.Identifier.ValueText;
                if (prop == "BackBufferWidth" || prop == "BackBufferHeight")
                {
                    firstHit = ma;
                    break;
                }
            }
            if (firstHit == null)
                return;

            string text = scopeNode.ToString();
            if (text.Contains("Game1.viewport", StringComparison.Ordinal) ||
                text.Contains("Game1.uiViewport", StringComparison.Ordinal) ||
                text.Contains("localMultiplayerWindow", StringComparison.Ordinal) ||
                text.Contains("Game1.game1.screen", StringComparison.Ordinal) ||
                text.Contains(".screen", StringComparison.Ordinal) ||
                text.Contains("IsSplitScreen", StringComparison.Ordinal) ||
                text.Contains("ScreenId", StringComparison.Ordinal) ||
                text.Contains("GraphicsDevice.Viewport", StringComparison.Ordinal) ||
                text.Contains("SetWindowSize", StringComparison.Ordinal))
            {
                return;
            }

            int line = GetLineNumber(firstHit);
            issues.Add(new ValidationIssue
            {
                Severity = "WARN",
                File = $"{relFile}:{line}",
                Message = $"Split-screen / multi-resolution hazard in `{memberLabel}`: `{firstHit}` reads the full OS window BackBuffer rather than the active player's split-screen viewport. Prefer `Game1.viewport` / `Game1.uiViewport` / `GraphicsDevice.Viewport` (or `Game1.game1.screen?.Width/Height` when non-null)."
            });
        }

        private static bool HasParameterTypeIn(MethodDeclarationSyntax method, HashSet<string> typeNames, out string? matchedParamName)
        {
            matchedParamName = null;
            foreach (var p in method.ParameterList.Parameters)
            {
                if (p.Type == null)
                    continue;
                string simple = ExtractSimpleTypeName(p.Type);
                if (typeNames.Contains(simple))
                {
                    matchedParamName = p.Identifier.ValueText;
                    return true;
                }
            }
            return false;
        }

        private static bool IsLikelyDrawMethod(MethodDeclarationSyntax method)
        {
            string name = method.Identifier.ValueText;
            if (name.Equals("draw", StringComparison.OrdinalIgnoreCase) ||
                name.StartsWith("Draw", StringComparison.Ordinal))
            {
                return method.ParameterList.Parameters.Any(p =>
                    p.Type != null && ExtractSimpleTypeName(p.Type) == "SpriteBatch");
            }
            return false;
        }

        private static bool IsInsideNestedLambdaOrLocalFunction(SyntaxNode node, SyntaxNode stopAt)
        {
            for (SyntaxNode? cur = node.Parent; cur != null && cur != stopAt; cur = cur.Parent)
            {
                if (cur is LambdaExpressionSyntax || cur is AnonymousMethodExpressionSyntax || cur is LocalFunctionStatementSyntax)
                    return true;
            }
            return false;
        }

        private static string? TryGetSecondLambdaParamName(LambdaExpressionSyntax lambda)
        {
            if (lambda is ParenthesizedLambdaExpressionSyntax pl && pl.ParameterList.Parameters.Count >= 2)
                return pl.ParameterList.Parameters[1].Identifier.ValueText;
            return null;
        }

        private static string? TryExtractLastMemberName(ExpressionSyntax expr)
        {
            if (expr is IdentifierNameSyntax id)
                return id.Identifier.ValueText;
            if (expr is MemberAccessExpressionSyntax ma)
                return ma.Name.Identifier.ValueText;
            return null;
        }

        private static string ExtractSimpleTypeName(TypeSyntax type)
        {
            if (type is IdentifierNameSyntax id)
                return id.Identifier.ValueText;
            if (type is QualifiedNameSyntax qn)
                return qn.Right.Identifier.ValueText;
            if (type is GenericNameSyntax gn)
                return gn.Identifier.ValueText;
            string raw = type.ToString();
            int dot = raw.LastIndexOf('.');
            return dot >= 0 ? raw.Substring(dot + 1) : raw;
        }

        private static int GetLineNumber(SyntaxNode node)
        {
            return node.GetLocation().GetLineSpan().StartLinePosition.Line + 1;
        }
    }
}
