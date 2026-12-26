using System;
using System.Collections;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Collections.Specialized;
using System.ComponentModel;
using System.Linq.Expressions;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Threading;
using ProGPU.Backend;
using PortableBitmapCacheBrushSource = ProGPU.Wpf.Interop.IPortableBitmapCacheBrushSource;
using PortableDrawingContentSource = ProGPU.Wpf.Interop.IPortableDrawingContentSource;
using PortableDrawingGroupChildrenSource = ProGPU.Wpf.Interop.IPortableDrawingGroupChildrenSource;
using PortableDrawingImageSource = ProGPU.Wpf.Interop.IPortableDrawingImageSource;
using PortableDrawingGroupState = ProGPU.Wpf.Interop.PortableDrawingGroupState;
using PortableDrawingGroupStateSource = ProGPU.Wpf.Interop.IPortableDrawingGroupStateSource;
using PortableGeometryDrawingStateSource = ProGPU.Wpf.Interop.IPortableGeometryDrawingStateSource;
using PortableGlyphRunDrawingStateSource = ProGPU.Wpf.Interop.IPortableGlyphRunDrawingStateSource;
using PortableImageDrawingStateSource = ProGPU.Wpf.Interop.IPortableImageDrawingStateSource;
using PortableInvalidationSource = ProGPU.Wpf.Interop.IPortableInvalidationSource;
using PortableNativeImageSource = ProGPU.Wpf.Interop.IPortableNativeImageSource;
using PortableRenderDataSource = ProGPU.Wpf.Interop.IPortableRenderDataSource;
using PortableShaderEffectSource = ProGPU.Wpf.Interop.IPortableShaderEffectSource;
using PortableShaderSamplerKind = ProGPU.Wpf.Interop.PortableShaderSamplerKind;
using PortableTileBrushSource = ProGPU.Wpf.Interop.IPortableTileBrushSource;
using PortableVisualChildrenSource = ProGPU.Wpf.Interop.IPortableVisualChildrenSource;
using PortableVisualLayoutState = ProGPU.Wpf.Interop.PortableVisualLayoutState;
using PortableVisualLayoutStateSource = ProGPU.Wpf.Interop.IPortableVisualLayoutStateSource;
using PortableVisualState = ProGPU.Wpf.Interop.PortableVisualState;
using PortableVisualStateSource = ProGPU.Wpf.Interop.IPortableVisualStateSource;

namespace System.Windows.Media.ProGPU.Composition.Mil;

public sealed class WpfVisualInvalidationTracker : IDisposable
{
    [ThreadStatic]
    private static HashSet<object>? s_registerTrackedDependenciesVisited;

    [ThreadStatic]
    private static HashSet<object>? s_enumerateTrackedDependenciesVisited;

    [Flags]
    private enum SourceCapabilities : uint
    {
        None = 0,
        VisualState = 1u << 0,
        VisualLayoutState = 1u << 1,
        VisualChildren = 1u << 2,
        RenderData = 1u << 3,
        DrawingContent = 1u << 4,
        DrawingImage = 1u << 5,
        NativeImage = 1u << 6,
        PenState = 1u << 7,
        GeometryDrawing = 1u << 8,
        ImageDrawing = 1u << 9,
        GlyphRunDrawing = 1u << 10,
        DrawingGroup = 1u << 11,
        DrawingGroupChildren = 1u << 12,
        BitmapCacheBrush = 1u << 13,
        TileBrush = 1u << 14,
        ShaderEffect = 1u << 15,
        Enumerable = 1u << 16,
        InvalidationSource = 1u << 17,
        TextureSource = 1u << 18,
        NotifyPropertyChanged = 1u << 19,
        NotifyCollectionChanged = 1u << 20,
        DirectWpfUIElement = 1u << 21,
        DirectWpfFrameworkElement = 1u << 22,
        DirectWpfStandardLayoutClip = 1u << 23,

        DependencyEdgesMask =
            VisualState | VisualLayoutState | VisualChildren | RenderData |
            DrawingContent | DrawingImage | NativeImage | PenState |
            GeometryDrawing | ImageDrawing | GlyphRunDrawing | DrawingGroup |
            BitmapCacheBrush | TileBrush | ShaderEffect | Enumerable,

        SubscriptionEventsMask =
            InvalidationSource | TextureSource | NotifyPropertyChanged | NotifyCollectionChanged
    }

    private static readonly ConcurrentDictionary<Type, SourceCapabilities> s_typeCapabilities = new();
    private static readonly ConditionalWeakTable<object, StrongBox<bool>> s_renderDataHasVisualEdges = new();
    private static readonly ConditionalWeakTable<object, StrongBox<bool>> s_renderDataHasSubscribableDeps = new();

#pragma warning disable CS0649
    private struct DirectWpfStateData
    {
        public bool HasVisualState;
        public global::ProGPU.Wpf.Interop.PortableVisualVisibility Visibility;
        public double OffsetX;
        public double OffsetY;
        public object? Transform;
        public object? Clip;
        public object? ExplicitUIElementClip;
        public double Opacity;
        public object? OpacityMask;
        public object? Effect;
        public object? BitmapEffect;
        public object? BitmapEffectInput;
        public object? CacheMode;
        public object? BitmapScalingMode;
        public object? EdgeMode;
        public object? ClearTypeHint;
        public object? TextRenderingMode;
        public object? TextHintingMode;
        public IList<double>? GuidelinesX;
        public IList<double>? GuidelinesY;
        public bool HasScrollableAreaClip;
        public double ScrollClipX;
        public double ScrollClipY;
        public double ScrollClipWidth;
        public double ScrollClipHeight;
        public bool HasLayoutState;
        public bool IsMeasureAndArrangeValid;
        public double RenderWidth;
        public double RenderHeight;
        public bool ClipToBounds;
        public object? LayoutClip;
    }
#pragma warning restore CS0649

    private delegate void ReadDirectWpfStateDelegate(object source, ref DirectWpfStateData data);

    private static int s_directWpfReaderInitState;
    private static ReadDirectWpfStateDelegate? s_readDirectWpfState;
    private static Func<object, object?>? s_getLayoutClip;
    private static Func<object, bool>? s_isFreezableFrozen;
    private static Type? s_wpfVisualType;
    private static Type? s_wpfUIElementType;
    private static Type? s_wpfFrameworkElementType;
    private static Type? s_wpfSizeType;
    private static Assembly? s_presentationCoreAssembly;
    private static Assembly? s_presentationFrameworkAssembly;

    private static void EnsureDirectWpfReaderInitialized(Type candidateType)
    {
        if (Volatile.Read(ref s_directWpfReaderInitState) != 0)
        {
            return;
        }

        // Only attempt initialization once a real WPF UIElement from PresentationCore/PresentationFramework is seen.
        Type? uiElementType = null;
        Type? visualType = null;
        Type? frameworkElementType = null;
        for (Type? cur = candidateType; cur != null; cur = cur.BaseType)
        {
            string? fullName = cur.FullName;
            if (fullName == "System.Windows.FrameworkElement" && cur.Assembly.GetName().Name == "PresentationFramework")
            {
                frameworkElementType = cur;
            }
            else if (fullName == "System.Windows.UIElement" && cur.Assembly.GetName().Name == "PresentationCore")
            {
                uiElementType = cur;
            }
            else if (fullName == "System.Windows.Media.Visual" && cur.Assembly.GetName().Name == "PresentationCore")
            {
                visualType = cur;
                break;
            }
        }

        if (visualType == null || uiElementType == null)
        {
            return;
        }

        if (Interlocked.CompareExchange(ref s_directWpfReaderInitState, 1, 0) != 0)
        {
            return;
        }

        try
        {
            Assembly coreAsm = visualType.Assembly;
            Assembly? fwAsm = frameworkElementType?.Assembly;
            if (fwAsm == null)
            {
                foreach (Assembly asm in AppDomain.CurrentDomain.GetAssemblies())
                {
                    if (asm.GetName().Name == "PresentationFramework")
                    {
                        fwAsm = asm;
                        frameworkElementType = fwAsm.GetType("System.Windows.FrameworkElement", throwOnError: false);
                        break;
                    }
                }
            }

            var reader = TryCompileDirectWpfStateReader(coreAsm, fwAsm, visualType, uiElementType, frameworkElementType, out var getLayoutClipDelegate, out var isFreezableFrozenDelegate);
            if (reader != null)
            {
                s_wpfVisualType = visualType;
                s_wpfUIElementType = uiElementType;
                s_wpfFrameworkElementType = frameworkElementType;
                s_wpfSizeType = uiElementType.GetProperty("RenderSize", BindingFlags.Public | BindingFlags.Instance)?.PropertyType;
                s_presentationCoreAssembly = coreAsm;
                s_presentationFrameworkAssembly = fwAsm;
                s_getLayoutClip = getLayoutClipDelegate;
                s_isFreezableFrozen = isFreezableFrozenDelegate;
                s_readDirectWpfState = reader;
            }
        }
        catch
        {
            // Fall back cleanly to IPortableVisualStateSource on any unexpected runtime shape.
        }
        finally
        {
            Volatile.Write(ref s_directWpfReaderInitState, 2);
        }
    }

    private static ReadDirectWpfStateDelegate? TryCompileDirectWpfStateReader(
        Assembly coreAsm,
        Assembly? fwAsm,
        Type visualType,
        Type uiElementType,
        Type? frameworkElementType,
        out Func<object, object?>? getLayoutClipDelegate,
        out Func<object, bool>? isFreezableFrozenDelegate)
    {
        getLayoutClipDelegate = null;
        isFreezableFrozenDelegate = null;

        Type? vthType = coreAsm.GetType("System.Windows.Media.VisualTreeHelper", throwOnError: false);
        Type? renderOptionsType = coreAsm.GetType("System.Windows.Media.RenderOptions", throwOnError: false);
        Type? textOptionsType = coreAsm.GetType("System.Windows.Media.TextOptions", throwOnError: false);
        Type? dependencyObjectType = uiElementType.BaseType?.BaseType;
        while (dependencyObjectType != null && dependencyObjectType.FullName != "System.Windows.DependencyObject")
        {
            dependencyObjectType = dependencyObjectType.BaseType;
        }
        if (vthType == null || renderOptionsType == null || textOptionsType == null || dependencyObjectType == null)
        {
            return null;
        }

        MethodInfo? getOffset = vthType.GetMethod("GetOffset", BindingFlags.Public | BindingFlags.Static, new[] { visualType });
        MethodInfo? getTransform = vthType.GetMethod("GetTransform", BindingFlags.Public | BindingFlags.Static, new[] { visualType });
        MethodInfo? getClip = vthType.GetMethod("GetClip", BindingFlags.Public | BindingFlags.Static, new[] { visualType });
        MethodInfo? getOpacity = vthType.GetMethod("GetOpacity", BindingFlags.Public | BindingFlags.Static, new[] { visualType });
        MethodInfo? getOpacityMask = vthType.GetMethod("GetOpacityMask", BindingFlags.Public | BindingFlags.Static, new[] { visualType });
        MethodInfo? getEffect = vthType.GetMethod("GetEffect", BindingFlags.Public | BindingFlags.Static, new[] { visualType });
        MethodInfo? getBitmapEffect = vthType.GetMethod("GetBitmapEffect", BindingFlags.Public | BindingFlags.Static, new[] { visualType });
        MethodInfo? getBitmapEffectInput = vthType.GetMethod("GetBitmapEffectInput", BindingFlags.Public | BindingFlags.Static, new[] { visualType });
        MethodInfo? getCacheMode = vthType.GetMethod("GetCacheMode", BindingFlags.Public | BindingFlags.Static, new[] { visualType });
        MethodInfo? getEdgeMode = vthType.GetMethod("GetEdgeMode", BindingFlags.Public | BindingFlags.Static, new[] { visualType });
        MethodInfo? getGuidelinesX = vthType.GetMethod("GetXSnappingGuidelines", BindingFlags.Public | BindingFlags.Static, new[] { visualType });
        MethodInfo? getGuidelinesY = vthType.GetMethod("GetYSnappingGuidelines", BindingFlags.Public | BindingFlags.Static, new[] { visualType });

        // Prefer direct Visual uncommon-field getters (matching Visual.TryGetPortableVisualState)
        // over RenderOptions/TextOptions inherited DependencyProperty lookups.
        MethodInfo? getVisualBsm = visualType.GetProperty("VisualBitmapScalingMode", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public)?.GetGetMethod(nonPublic: true);
        MethodInfo? getVisualCth = visualType.GetProperty("VisualClearTypeHint", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public)?.GetGetMethod(nonPublic: true);
        MethodInfo? getVisualTrm = visualType.GetProperty("VisualTextRenderingMode", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public)?.GetGetMethod(nonPublic: true);
        MethodInfo? getVisualThm = visualType.GetProperty("VisualTextHintingMode", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public)?.GetGetMethod(nonPublic: true);

        MethodInfo? getBitmapScalingMode = getVisualBsm ?? renderOptionsType.GetMethod("GetBitmapScalingMode", BindingFlags.Public | BindingFlags.Static, new[] { dependencyObjectType });
        MethodInfo? getClearTypeHint = getVisualCth ?? renderOptionsType.GetMethod("GetClearTypeHint", BindingFlags.Public | BindingFlags.Static, new[] { dependencyObjectType });
        MethodInfo? getTextRenderingMode = getVisualTrm ?? textOptionsType.GetMethod("GetTextRenderingMode", BindingFlags.Public | BindingFlags.Static, new[] { dependencyObjectType });
        MethodInfo? getTextHintingMode = getVisualThm ?? textOptionsType.GetMethod("GetTextHintingMode", BindingFlags.Public | BindingFlags.Static, new[] { dependencyObjectType });

        PropertyInfo? visibilityProp = uiElementType.GetProperty("Visibility", BindingFlags.Public | BindingFlags.Instance);
        PropertyInfo? renderSizeProp = uiElementType.GetProperty("RenderSize", BindingFlags.Public | BindingFlags.Instance);
        PropertyInfo? clipToBoundsProp = uiElementType.GetProperty("ClipToBounds", BindingFlags.Public | BindingFlags.Instance);
        PropertyInfo? uiClipProp = uiElementType.GetProperty("Clip", BindingFlags.Public | BindingFlags.Instance);
        PropertyInfo? isMeasureValidProp = uiElementType.GetProperty("IsMeasureValid", BindingFlags.Public | BindingFlags.Instance);
        PropertyInfo? isArrangeValidProp = uiElementType.GetProperty("IsArrangeValid", BindingFlags.Public | BindingFlags.Instance);
        PropertyInfo? scrollableAreaClipProp = visualType.GetProperty("VisualScrollableAreaClip", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);

        if (getOffset == null || getTransform == null || getClip == null || getOpacity == null ||
            getOpacityMask == null || getEffect == null || getBitmapEffect == null ||
            getBitmapEffectInput == null || getCacheMode == null || getEdgeMode == null ||
            getGuidelinesX == null || getGuidelinesY == null || getBitmapScalingMode == null ||
            getClearTypeHint == null || getTextRenderingMode == null || getTextHintingMode == null ||
            visibilityProp == null || renderSizeProp == null || clipToBoundsProp == null)
        {
            return null;
        }

        if (fwAsm != null && frameworkElementType != null)
        {
            Type? layoutInfoType = fwAsm.GetType("System.Windows.Controls.Primitives.LayoutInformation", throwOnError: false);
            MethodInfo? getLayoutClip = layoutInfoType?.GetMethod("GetLayoutClip", BindingFlags.Public | BindingFlags.Static, new[] { frameworkElementType });
            if (getLayoutClip != null)
            {
                var lcParam = Expression.Parameter(typeof(object), "source");
                var lcBody = Expression.Condition(
                    Expression.TypeIs(lcParam, frameworkElementType),
                    Expression.Convert(Expression.Call(getLayoutClip, Expression.Convert(lcParam, frameworkElementType)), typeof(object)),
                    Expression.Constant(null, typeof(object)));
                getLayoutClipDelegate = Expression.Lambda<Func<object, object?>>(lcBody, lcParam).Compile();
            }
        }

        Type? freezableType = coreAsm.GetType("System.Windows.Freezable", throwOnError: false)
            ?? dependencyObjectType.Assembly.GetType("System.Windows.Freezable", throwOnError: false);
        PropertyInfo? isFrozenProp = freezableType?.GetProperty("IsFrozen", BindingFlags.Public | BindingFlags.Instance);
        if (freezableType != null && isFrozenProp != null)
        {
            var frzParam = Expression.Parameter(typeof(object), "obj");
            var frzBody = Expression.AndAlso(
                Expression.TypeIs(frzParam, freezableType),
                Expression.Property(Expression.Convert(frzParam, freezableType), isFrozenProp));
            isFreezableFrozenDelegate = Expression.Lambda<Func<object, bool>>(frzBody, frzParam).Compile();
        }

        var sourceParam = Expression.Parameter(typeof(object), "source");
        var dataParam = Expression.Parameter(typeof(DirectWpfStateData).MakeByRefType(), "data");
        var uiVar = Expression.Variable(uiElementType, "ui");
        var offsetVar = Expression.Variable(getOffset.ReturnType, "offset");
        var sizeVar = Expression.Variable(renderSizeProp.PropertyType, "size");
        var edgeVar = Expression.Variable(getEdgeMode.ReturnType, "edge");
        var bsmVar = Expression.Variable(getBitmapScalingMode.ReturnType, "bsm");
        var cthVar = Expression.Variable(getClearTypeHint.ReturnType, "cth");
        var trmVar = Expression.Variable(getTextRenderingMode.ReturnType, "trm");
        var thmVar = Expression.Variable(getTextHintingMode.ReturnType, "thm");

        Expression CallGetter(MethodInfo m) => m.IsStatic ? Expression.Call(m, uiVar) : Expression.Call(uiVar, m);

        var stmts = new List<Expression>
        {
            Expression.Assign(uiVar, Expression.Convert(sourceParam, uiElementType)),
            Expression.Assign(Expression.Field(dataParam, nameof(DirectWpfStateData.HasVisualState)), Expression.Constant(true)),
            Expression.Assign(
                Expression.Field(dataParam, nameof(DirectWpfStateData.Visibility)),
                Expression.Convert(
                    Expression.Convert(Expression.Property(uiVar, visibilityProp), typeof(int)),
                    typeof(global::ProGPU.Wpf.Interop.PortableVisualVisibility))),
            Expression.Assign(offsetVar, Expression.Call(getOffset, uiVar)),
            Expression.Assign(Expression.Field(dataParam, nameof(DirectWpfStateData.OffsetX)), Expression.Property(offsetVar, "X")),
            Expression.Assign(Expression.Field(dataParam, nameof(DirectWpfStateData.OffsetY)), Expression.Property(offsetVar, "Y")),
            Expression.Assign(Expression.Field(dataParam, nameof(DirectWpfStateData.Transform)), Expression.Convert(Expression.Call(getTransform, uiVar), typeof(object))),
            Expression.Assign(Expression.Field(dataParam, nameof(DirectWpfStateData.Clip)), Expression.Convert(Expression.Call(getClip, uiVar), typeof(object))),
            Expression.Assign(Expression.Field(dataParam, nameof(DirectWpfStateData.Opacity)), Expression.Call(getOpacity, uiVar)),
            Expression.Assign(Expression.Field(dataParam, nameof(DirectWpfStateData.OpacityMask)), Expression.Convert(Expression.Call(getOpacityMask, uiVar), typeof(object))),
            Expression.Assign(Expression.Field(dataParam, nameof(DirectWpfStateData.Effect)), Expression.Convert(Expression.Call(getEffect, uiVar), typeof(object))),
            Expression.Assign(Expression.Field(dataParam, nameof(DirectWpfStateData.BitmapEffect)), Expression.Convert(Expression.Call(getBitmapEffect, uiVar), typeof(object))),
            Expression.Assign(Expression.Field(dataParam, nameof(DirectWpfStateData.BitmapEffectInput)), Expression.Convert(Expression.Call(getBitmapEffectInput, uiVar), typeof(object))),
            Expression.Assign(Expression.Field(dataParam, nameof(DirectWpfStateData.CacheMode)), Expression.Convert(Expression.Call(getCacheMode, uiVar), typeof(object))),
            Expression.Assign(edgeVar, Expression.Call(getEdgeMode, uiVar)),
            Expression.IfThen(
                Expression.NotEqual(Expression.Convert(edgeVar, typeof(int)), Expression.Constant(0)),
                Expression.Assign(Expression.Field(dataParam, nameof(DirectWpfStateData.EdgeMode)), Expression.Convert(edgeVar, typeof(object)))),
            Expression.Assign(bsmVar, CallGetter(getBitmapScalingMode)),
            Expression.IfThen(
                Expression.NotEqual(Expression.Convert(bsmVar, typeof(int)), Expression.Constant(0)),
                Expression.Assign(Expression.Field(dataParam, nameof(DirectWpfStateData.BitmapScalingMode)), Expression.Convert(bsmVar, typeof(object)))),
            Expression.Assign(cthVar, CallGetter(getClearTypeHint)),
            Expression.IfThen(
                Expression.NotEqual(Expression.Convert(cthVar, typeof(int)), Expression.Constant(0)),
                Expression.Assign(Expression.Field(dataParam, nameof(DirectWpfStateData.ClearTypeHint)), Expression.Convert(cthVar, typeof(object)))),
            Expression.Assign(trmVar, CallGetter(getTextRenderingMode)),
            Expression.IfThen(
                Expression.NotEqual(Expression.Convert(trmVar, typeof(int)), Expression.Constant(0)),
                Expression.Assign(Expression.Field(dataParam, nameof(DirectWpfStateData.TextRenderingMode)), Expression.Convert(trmVar, typeof(object)))),
            Expression.Assign(thmVar, CallGetter(getTextHintingMode)),
            Expression.IfThen(
                Expression.NotEqual(Expression.Convert(thmVar, typeof(int)), Expression.Constant(0)),
                Expression.Assign(Expression.Field(dataParam, nameof(DirectWpfStateData.TextHintingMode)), Expression.Convert(thmVar, typeof(object)))),
            Expression.Assign(Expression.Field(dataParam, nameof(DirectWpfStateData.GuidelinesX)), Expression.TypeAs(Expression.Call(getGuidelinesX, uiVar), typeof(IList<double>))),
            Expression.Assign(Expression.Field(dataParam, nameof(DirectWpfStateData.GuidelinesY)), Expression.TypeAs(Expression.Call(getGuidelinesY, uiVar), typeof(IList<double>))),
            Expression.Assign(Expression.Field(dataParam, nameof(DirectWpfStateData.HasLayoutState)), Expression.Constant(true)),
            Expression.Assign(sizeVar, Expression.Property(uiVar, renderSizeProp)),
            Expression.Assign(Expression.Field(dataParam, nameof(DirectWpfStateData.RenderWidth)), Expression.Property(sizeVar, "Width")),
            Expression.Assign(Expression.Field(dataParam, nameof(DirectWpfStateData.RenderHeight)), Expression.Property(sizeVar, "Height")),
            Expression.Assign(Expression.Field(dataParam, nameof(DirectWpfStateData.ClipToBounds)), Expression.Property(uiVar, clipToBoundsProp))
        };

        if (isMeasureValidProp != null && isArrangeValidProp != null)
        {
            stmts.Add(Expression.Assign(
                Expression.Field(dataParam, nameof(DirectWpfStateData.IsMeasureAndArrangeValid)),
                Expression.AndAlso(
                    Expression.Property(uiVar, isMeasureValidProp),
                    Expression.Property(uiVar, isArrangeValidProp))));
        }

        if (uiClipProp != null)
        {
            stmts.Add(Expression.IfThen(
                Expression.NotEqual(
                    Expression.Field(dataParam, nameof(DirectWpfStateData.Clip)),
                    Expression.Constant(null, typeof(object))),
                Expression.Assign(
                    Expression.Field(dataParam, nameof(DirectWpfStateData.ExplicitUIElementClip)),
                    Expression.Convert(Expression.Property(uiVar, uiClipProp), typeof(object)))));
        }

        var vars = new List<ParameterExpression>
        {
            uiVar, offsetVar, sizeVar, edgeVar, bsmVar, cthVar, trmVar, thmVar
        };

        if (scrollableAreaClipProp?.GetGetMethod(nonPublic: true) is { } getScrollableAreaClip &&
            Nullable.GetUnderlyingType(scrollableAreaClipProp.PropertyType) is { } scrollRectType)
        {
            var scrollClipVar = Expression.Variable(scrollableAreaClipProp.PropertyType, "scrollClip");
            var scrollRectVar = Expression.Variable(scrollRectType, "scrollRect");
            vars.Add(scrollClipVar);
            vars.Add(scrollRectVar);
            stmts.Add(Expression.Assign(scrollClipVar, Expression.Call(uiVar, getScrollableAreaClip)));
            stmts.Add(
                Expression.IfThen(
                    Expression.Property(scrollClipVar, "HasValue"),
                    Expression.Block(
                        Expression.Assign(scrollRectVar, Expression.Property(scrollClipVar, "Value")),
                        Expression.Assign(Expression.Field(dataParam, nameof(DirectWpfStateData.HasScrollableAreaClip)), Expression.Constant(true)),
                        Expression.Assign(Expression.Field(dataParam, nameof(DirectWpfStateData.ScrollClipX)), Expression.Property(scrollRectVar, "X")),
                        Expression.Assign(Expression.Field(dataParam, nameof(DirectWpfStateData.ScrollClipY)), Expression.Property(scrollRectVar, "Y")),
                        Expression.Assign(Expression.Field(dataParam, nameof(DirectWpfStateData.ScrollClipWidth)), Expression.Property(scrollRectVar, "Width")),
                        Expression.Assign(Expression.Field(dataParam, nameof(DirectWpfStateData.ScrollClipHeight)), Expression.Property(scrollRectVar, "Height")))));
        }

        var body = Expression.Block(vars, stmts);
        return Expression.Lambda<ReadDirectWpfStateDelegate>(body, sourceParam, dataParam).Compile();
    }

    private static SourceCapabilities GetSourceCapabilities(object source)
    {
        Type type = source.GetType();
        if (s_typeCapabilities.TryGetValue(type, out SourceCapabilities cached))
        {
            return cached;
        }

        SourceCapabilities caps = SourceCapabilities.None;
        if (source is PortableVisualStateSource) caps |= SourceCapabilities.VisualState;
        if (source is PortableVisualLayoutStateSource) caps |= SourceCapabilities.VisualLayoutState;
        if (source is PortableVisualChildrenSource) caps |= SourceCapabilities.VisualChildren;
        if (source is PortableRenderDataSource) caps |= SourceCapabilities.RenderData;
        if (source is PortableDrawingContentSource) caps |= SourceCapabilities.DrawingContent;
        if (source is PortableDrawingImageSource) caps |= SourceCapabilities.DrawingImage;
        if (source is PortableNativeImageSource) caps |= SourceCapabilities.NativeImage;
        if (source is global::ProGPU.Wpf.Interop.IPortablePenStateSource) caps |= SourceCapabilities.PenState;
        if (source is PortableGeometryDrawingStateSource) caps |= SourceCapabilities.GeometryDrawing;
        if (source is PortableImageDrawingStateSource) caps |= SourceCapabilities.ImageDrawing;
        if (source is PortableGlyphRunDrawingStateSource) caps |= SourceCapabilities.GlyphRunDrawing;
        if (source is PortableDrawingGroupStateSource) caps |= SourceCapabilities.DrawingGroup;
        if (source is PortableDrawingGroupChildrenSource) caps |= SourceCapabilities.DrawingGroupChildren;
        if (source is PortableBitmapCacheBrushSource) caps |= SourceCapabilities.BitmapCacheBrush;
        if (source is PortableTileBrushSource) caps |= SourceCapabilities.TileBrush;
        if (source is PortableShaderEffectSource) caps |= SourceCapabilities.ShaderEffect;
        if (source is IEnumerable) caps |= SourceCapabilities.Enumerable;
        if (source is PortableInvalidationSource) caps |= SourceCapabilities.InvalidationSource;
        if (source is IProGpuInvalidatingTextureSource) caps |= SourceCapabilities.TextureSource;
        if (source is INotifyPropertyChanged) caps |= SourceCapabilities.NotifyPropertyChanged;
        if (source is INotifyCollectionChanged) caps |= SourceCapabilities.NotifyCollectionChanged;

        if ((caps & (SourceCapabilities.VisualState | SourceCapabilities.VisualLayoutState)) ==
            (SourceCapabilities.VisualState | SourceCapabilities.VisualLayoutState))
        {
            EnsureDirectWpfReaderInitialized(type);
            if (s_readDirectWpfState != null &&
                s_wpfUIElementType != null &&
                s_wpfUIElementType.IsAssignableFrom(type) &&
                UsesStandardWpfPortableStateImplementation(type))
            {
                caps |= SourceCapabilities.DirectWpfUIElement;
                if (s_wpfFrameworkElementType != null && s_wpfFrameworkElementType.IsAssignableFrom(type))
                {
                    caps |= SourceCapabilities.DirectWpfFrameworkElement;
                    MethodInfo? getLayoutClipMethod = s_wpfSizeType != null
                        ? type.GetMethod(
                            "GetLayoutClip",
                            BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public,
                            binder: null,
                            types: new[] { s_wpfSizeType },
                            modifiers: null)
                        : null;
                    if (getLayoutClipMethod != null &&
                        (getLayoutClipMethod.DeclaringType == s_wpfFrameworkElementType ||
                         getLayoutClipMethod.DeclaringType == s_wpfUIElementType))
                    {
                        caps |= SourceCapabilities.DirectWpfStandardLayoutClip;
                    }
                }
            }
        }

        s_typeCapabilities.TryAdd(type, caps);
        return caps;
    }

    private static bool UsesStandardWpfPortableStateImplementation(Type type)
    {
        if (type.Assembly == s_presentationCoreAssembly ||
            type.Assembly == s_presentationFrameworkAssembly)
        {
            return true;
        }

        try
        {
            InterfaceMapping stateMap = type.GetInterfaceMap(typeof(PortableVisualStateSource));
            for (int i = 0; i < stateMap.TargetMethods.Length; i++)
            {
                Assembly? asm = stateMap.TargetMethods[i].DeclaringType?.Assembly;
                if (asm != s_presentationCoreAssembly && asm != s_presentationFrameworkAssembly)
                {
                    return false;
                }
            }

            InterfaceMapping layoutMap = type.GetInterfaceMap(typeof(PortableVisualLayoutStateSource));
            for (int i = 0; i < layoutMap.TargetMethods.Length; i++)
            {
                Assembly? asm = layoutMap.TargetMethods[i].DeclaringType?.Assembly;
                if (asm != s_presentationCoreAssembly && asm != s_presentationFrameworkAssembly)
                {
                    return false;
                }
            }

            return true;
        }
        catch
        {
            return false;
        }
    }

    private static bool RenderDataHasVisualEdges(global::ProGPU.Wpf.Interop.PortableRenderDataSnapshot snapshot)
    {
        if (s_renderDataHasVisualEdges.TryGetValue(snapshot, out StrongBox<bool>? cached))
        {
            return cached.Value;
        }

        bool hasEdges = false;
        var dependents = snapshot.DependentResources;
        for (int i = 0; i < dependents.Count; i++)
        {
            object? dep = dependents[i];
            if (dep == null || IsTerminalValue(dep))
            {
                continue;
            }

            SourceCapabilities depCaps = GetSourceCapabilities(dep);
            if ((depCaps & SourceCapabilities.DependencyEdgesMask) == 0)
            {
                continue;
            }

            // A Pen whose brush has no dependency edges (e.g. SolidColorBrush) cannot reach any visual.
            if (depCaps == (depCaps & (SourceCapabilities.PenState | SourceCapabilities.SubscriptionEventsMask)) &&
                dep is global::ProGPU.Wpf.Interop.IPortablePenStateSource penSource &&
                penSource.TryGetPortablePenState(out var penState))
            {
                object? brush = penState.Brush;
                if (brush == null || IsTerminalValue(brush) ||
                    (GetSourceCapabilities(brush) & SourceCapabilities.DependencyEdgesMask) == 0)
                {
                    continue;
                }
            }

            hasEdges = true;
            break;
        }

        s_renderDataHasVisualEdges.AddOrUpdate(snapshot, new StrongBox<bool>(hasEdges));
        return hasEdges;
    }

    private static bool RenderDataHasSubscribableOrVisualDeps(global::ProGPU.Wpf.Interop.PortableRenderDataSnapshot snapshot)
    {
        if (s_renderDataHasSubscribableDeps.TryGetValue(snapshot, out StrongBox<bool>? cached))
        {
            return cached.Value;
        }

        bool hasSubscribable = false;
        var dependents = snapshot.DependentResources;
        for (int i = 0; i < dependents.Count; i++)
        {
            object? dep = dependents[i];
            if (dep == null || IsTerminalValue(dep))
            {
                continue;
            }

            SourceCapabilities depCaps = GetSourceCapabilities(dep);
            bool hasOtherEvents = (depCaps & (SourceCapabilities.TextureSource |
                                              SourceCapabilities.NotifyPropertyChanged |
                                              SourceCapabilities.NotifyCollectionChanged)) != 0;
            bool isFrozen = s_isFreezableFrozen != null && s_isFreezableFrozen(dep);
            bool canSubscribe = hasOtherEvents ||
                ((depCaps & SourceCapabilities.InvalidationSource) != 0 && !isFrozen);
            if (canSubscribe)
            {
                hasSubscribable = true;
                break;
            }

            if ((depCaps & SourceCapabilities.DependencyEdgesMask) == 0)
            {
                continue;
            }

            // A frozen Pen whose brush is frozen and has no dependency edges cannot invalidate or reach visuals.
            if (depCaps == (depCaps & (SourceCapabilities.PenState | SourceCapabilities.SubscriptionEventsMask)) &&
                dep is global::ProGPU.Wpf.Interop.IPortablePenStateSource penSource &&
                penSource.TryGetPortablePenState(out var penState))
            {
                object? brush = penState.Brush;
                if (brush == null || IsTerminalValue(brush))
                {
                    continue;
                }

                SourceCapabilities brushCaps = GetSourceCapabilities(brush);
                bool brushFrozen = s_isFreezableFrozen != null && s_isFreezableFrozen(brush);
                bool brushCanSub =
                    (brushCaps & (SourceCapabilities.TextureSource |
                                  SourceCapabilities.NotifyPropertyChanged |
                                  SourceCapabilities.NotifyCollectionChanged)) != 0 ||
                    ((brushCaps & SourceCapabilities.InvalidationSource) != 0 && !brushFrozen);
                if (!brushCanSub && (brushCaps & SourceCapabilities.DependencyEdgesMask) == 0)
                {
                    continue;
                }
            }

            hasSubscribable = true;
            break;
        }

        s_renderDataHasSubscribableDeps.AddOrUpdate(snapshot, new StrongBox<bool>(hasSubscribable));
        return hasSubscribable;
    }

    private static void ResolveDirectLayoutClip(
        object source,
        SourceCapabilities caps,
        in DirectWpfStateData directData,
        bool hasPreviousState,
        in VisualStateSnapshot previousState,
        out bool reusePreviousKey,
        out object? layoutClip)
    {
        reusePreviousKey = false;
        layoutClip = null;
        if ((caps & SourceCapabilities.DirectWpfFrameworkElement) == 0)
        {
            return;
        }

        if ((caps & SourceCapabilities.DirectWpfStandardLayoutClip) != 0)
        {
            if (!directData.IsMeasureAndArrangeValid || directData.Clip == null)
            {
                return;
            }

            // When UIElement.Clip is null, UIElement.ensureClip stores the exact
            // FrameworkElement.GetLayoutClip geometry directly in VisualClip (directData.Clip),
            // avoiding per-frame LayoutInformation.GetLayoutClip RectangleGeometry allocations.
            if (directData.ExplicitUIElementClip == null)
            {
                if (hasPreviousState &&
                    previousState.HasLayoutClipProperty &&
                    ReferenceEquals(previousState.ClipReference, directData.Clip))
                {
                    reusePreviousKey = true;
                    return;
                }

                layoutClip = directData.Clip;
                return;
            }

            if (hasPreviousState &&
                previousState.HasLayoutClipProperty &&
                ReferenceEquals(previousState.ClipReference, directData.Clip) &&
                previousState.ClipToBounds == directData.ClipToBounds &&
                previousState.RenderWidth.Equals(directData.RenderWidth) &&
                previousState.RenderHeight.Equals(directData.RenderHeight))
            {
                reusePreviousKey = true;
                return;
            }
        }

        layoutClip = s_getLayoutClip?.Invoke(source);
    }

    private sealed class SourceSubscriptionEntry
    {
        public InvalidationSubscription First;
        public InvalidationSubscription Second;
        public InvalidationSubscription Third;
        public int Count;

        public void Add(InvalidationSubscription subscription)
        {
            switch (Count)
            {
                case 0: First = subscription; break;
                case 1: Second = subscription; break;
                default: Third = subscription; break;
            }
            Count++;
        }

        public void DisposeAll()
        {
            if (Count >= 3) Third.Dispose();
            if (Count >= 2) Second.Dispose();
            if (Count >= 1) First.Dispose();
            Count = 0;
        }
    }

    private readonly Dictionary<object, SourceSubscriptionEntry> _subscriptionsBySource = new(ReferenceEqualityComparer.Instance);
    private int _subscriptionCount;
    private readonly Dictionary<object, VisualStateSnapshot> _visualStateSnapshots = new(ReferenceEqualityComparer.Instance);
    private readonly Dictionary<object, object?[]> _visualChildrenSnapshots = new(ReferenceEqualityComparer.Instance);
    private readonly HashSet<object> _dirtySources = new(ReferenceEqualityComparer.Instance);
    private readonly List<object> _changedSources = new();
    private readonly HashSet<object> _visualStateTraversalVisited = new(ReferenceEqualityComparer.Instance);
    private readonly HashSet<object> _visualChildrenCurrentSources = new(ReferenceEqualityComparer.Instance);
    private readonly HashSet<object> _subscriptionTraversalVisited = new(ReferenceEqualityComparer.Instance);
    private readonly HashSet<object> _pendingSourceRefreshes = new(ReferenceEqualityComparer.Instance);
    private readonly HashSet<object> _sourcesWithSubscribedRenderDataDeps = new(ReferenceEqualityComparer.Instance);
    private object? _root;
    private object? _lastDirtySource;
    private bool _isDirty;
    private bool _isRefreshing;
    private bool _subscriptionsNeedRefresh;

    public event EventHandler? Invalidated;

    public object? Root => _root;

    public bool IsDirty => _isDirty;

    public int SubscriptionCount => _subscriptionCount;

    public int VisualStateSnapshotCount => _visualStateSnapshots.Count;

    public int DirtySourceCount => _dirtySources.Count;

    public object? LastDirtySource => _lastDirtySource;

    public IReadOnlyCollection<object> DirtySources => _dirtySources;

    internal HashSet<object> DirtySourceSet => _dirtySources;

    internal static IReadOnlyList<object> EnumerateTrackedDependencies(object? source)
    {
        if (source == null)
        {
            return Array.Empty<object>();
        }

        var dependencies = new List<object>();
        var visited = s_enumerateTrackedDependenciesVisited;
        if (visited == null)
        {
            visited = new HashSet<object>(ReferenceEqualityComparer.Instance);
            s_enumerateTrackedDependenciesVisited = visited;
        }
        else if (visited.Count != 0)
        {
            var reentrantVisited = new HashSet<object>(ReferenceEqualityComparer.Instance);
            try
            {
                CollectTrackedDependencies(source, dependencies, reentrantVisited);
                return dependencies;
            }
            finally
            {
                reentrantVisited.Clear();
            }
        }

        try
        {
            CollectTrackedDependencies(source, dependencies, visited);
            return dependencies;
        }
        finally
        {
            visited.Clear();
        }
    }

    internal static bool RegisterTrackedDependencies(
        IWpfRetainedVisualBranchSink sink,
        object? source)
    {
        if (source == null || IsTerminalValue(source))
        {
            return false;
        }

        var visited = s_registerTrackedDependenciesVisited;
        if (visited == null)
        {
            visited = new HashSet<object>(ReferenceEqualityComparer.Instance);
            s_registerTrackedDependenciesVisited = visited;
        }
        else if (visited.Count != 0)
        {
            var reentrantVisited = new HashSet<object>(ReferenceEqualityComparer.Instance);
            try
            {
                return RegisterTrackedDependencies(sink, source, reentrantVisited);
            }
            finally
            {
                reentrantVisited.Clear();
            }
        }

        try
        {
            return RegisterTrackedDependencies(sink, source, visited);
        }
        finally
        {
            visited.Clear();
        }
    }

    public void AttachIfChanged(object? root)
    {
        if (!ReferenceEquals(_root, root))
        {
            Attach(root);
        }
    }

    public void Attach(object? root)
    {
        Detach();
        _root = root;

        if (root == null)
        {
            return;
        }

        SubscribeGraph(root);
        MarkDirty(root);
    }

    public bool ConsumeDirty()
    {
        var wasDirty = _isDirty;
        _isDirty = false;
        _dirtySources.Clear();
        _lastDirtySource = null;
        RefreshSubscriptionsIfNeeded();
        return wasDirty;
    }

    public bool DetectVersionChanges()
    {
        if (_root == null)
        {
            return false;
        }

        // A resource notification may precede visual state or child changes
        // that have no invalidation event. Collect those changes even while
        // dirty, before branch replay and ConsumeDirty refresh the snapshots.
        _changedSources.Clear();
        _visualStateTraversalVisited.Clear();
        _visualChildrenCurrentSources.Clear();
        try
        {
            bool structureOrReferenceChanged = CollectVisualStateAndChildrenChanges(
                _root,
                _visualStateSnapshots,
                _visualChildrenSnapshots,
                _visualChildrenCurrentSources,
                _changedSources,
                _visualStateTraversalVisited);
            int beforeRemoved = _changedSources.Count;
            CollectRemovedVisualStateSources(
                _visualStateSnapshots,
                _visualStateTraversalVisited,
                _changedSources);
            CollectRemovedVisualChildrenSources(
                _visualChildrenSnapshots,
                _visualChildrenCurrentSources,
                _changedSources);
            if (_changedSources.Count != beforeRemoved)
            {
                structureOrReferenceChanged = true;
            }

            if (_changedSources.Count == 0)
            {
                return _isDirty;
            }

            if (structureOrReferenceChanged)
            {
                MarkDirtyListAndRefresh(_changedSources);
            }
            else
            {
                MarkDirtyListWithoutRefresh(_changedSources);
            }
            return true;
        }
        finally
        {
            _changedSources.Clear();
            _visualStateTraversalVisited.Clear();
            _visualChildrenCurrentSources.Clear();
        }
    }

    public void MarkDirty()
    {
        MarkDirty(null);
    }

    public void MarkDirty(object? source)
    {
        var shouldRaiseInvalidated = MarkDirtyCore(source);
        RaiseInvalidatedIfNeeded(shouldRaiseInvalidated);
    }

    private bool MarkDirtyCore(object? source)
    {
        if (source != null)
        {
            _dirtySources.Add(source);
            _lastDirtySource = source;
        }

        if (_isDirty)
        {
            return false;
        }

        _isDirty = true;
        return true;
    }

    private void RaiseInvalidatedIfNeeded(bool shouldRaiseInvalidated)
    {
        if (shouldRaiseInvalidated)
        {
            Invalidated?.Invoke(this, EventArgs.Empty);
        }
    }

    public void Detach()
    {
        ClearSubscriptions();
        _visualStateSnapshots.Clear();
        _visualChildrenSnapshots.Clear();
        _dirtySources.Clear();
        _changedSources.Clear();
        _visualStateTraversalVisited.Clear();
        _visualChildrenCurrentSources.Clear();
        _subscriptionTraversalVisited.Clear();
        _pendingSourceRefreshes.Clear();
        _sourcesWithSubscribedRenderDataDeps.Clear();
        _root = null;
        _lastDirtySource = null;
        _isDirty = false;
        _subscriptionsNeedRefresh = false;
    }

    public void Dispose()
    {
        Detach();
    }

    private void MarkDirtyAndRefresh(object? source)
    {
        MarkDirty(source);
        if (source == null)
        {
            RequestSubscriptionRefresh();
            return;
        }

        SourceCapabilities caps = GetSourceCapabilities(source);
        if ((caps & SourceCapabilities.DependencyEdgesMask) != 0)
        {
            if ((caps & SourceCapabilities.DirectWpfUIElement) != 0 && !_subscriptionsNeedRefresh)
            {
                if (_root != null)
                {
                    _pendingSourceRefreshes.Add(source);
                }
            }
            else
            {
                RequestSubscriptionRefresh();
            }
        }
    }

    private void MarkDirtyListAndRefresh(IReadOnlyList<object> sources)
    {
        var shouldRaiseInvalidated = false;
        for (var i = 0; i < sources.Count; i++)
        {
            shouldRaiseInvalidated |= MarkDirtyCore(sources[i]);
        }

        RaiseInvalidatedIfNeeded(shouldRaiseInvalidated);
        RequestSubscriptionRefresh();
    }

    private void MarkDirtyListWithoutRefresh(IReadOnlyList<object> sources)
    {
        var shouldRaiseInvalidated = false;
        for (var i = 0; i < sources.Count; i++)
        {
            shouldRaiseInvalidated |= MarkDirtyCore(sources[i]);
        }

        RaiseInvalidatedIfNeeded(shouldRaiseInvalidated);
    }

    private void RequestSubscriptionRefresh()
    {
        if (_root != null)
        {
            _subscriptionsNeedRefresh = true;
        }
    }

    private void RefreshSubscriptionsIfNeeded()
    {
        if (_subscriptionsNeedRefresh)
        {
            _pendingSourceRefreshes.Clear();
            RefreshSubscriptions();
            return;
        }

        if (_pendingSourceRefreshes.Count == 0 || _root == null)
        {
            return;
        }

        bool needsFullRefresh = false;
        foreach (object dirtySource in _pendingSourceRefreshes)
        {
            if (_sourcesWithSubscribedRenderDataDeps.Contains(dirtySource))
            {
                needsFullRefresh = true;
                break;
            }

            SourceCapabilities caps = GetSourceCapabilities(dirtySource);
            if ((caps & SourceCapabilities.DrawingContent) != 0 &&
                dirtySource is PortableDrawingContentSource drawingContentSource &&
                drawingContentSource.TryGetPortableDrawingContent(out var drawingContent) &&
                drawingContent != null)
            {
                needsFullRefresh = true;
                break;
            }

            if ((caps & SourceCapabilities.RenderData) != 0 &&
                dirtySource is PortableRenderDataSource renderDataSource &&
                renderDataSource.TryGetPortableRenderDataSnapshot(out var renderDataSnapshot) &&
                RenderDataHasSubscribableOrVisualDeps(renderDataSnapshot))
            {
                needsFullRefresh = true;
                break;
            }
        }

        _pendingSourceRefreshes.Clear();
        if (needsFullRefresh)
        {
            RefreshSubscriptions();
        }
    }

    private void RefreshSubscriptions()
    {
        if (_root == null)
        {
            _subscriptionsNeedRefresh = false;
            return;
        }

        if (_isRefreshing)
        {
            return;
        }

        _isRefreshing = true;
        try
        {
            _subscriptionsNeedRefresh = false;
            SubscribeGraph(_root, incrementalRefresh: true);
        }
        finally
        {
            _isRefreshing = false;
        }
    }

    private void SubscribeGraph(object root, bool incrementalRefresh = false)
    {
        _subscriptionTraversalVisited.Clear();
        _visualChildrenCurrentSources.Clear();
        _sourcesWithSubscribedRenderDataDeps.Clear();
        try
        {
            SubscribeObject(root, _subscriptionTraversalVisited);
            if (incrementalRefresh)
            {
                RemoveStaleSubscriptions(_subscriptionTraversalVisited);
                RemoveStaleVisualStateSnapshots(_visualStateSnapshots, _subscriptionTraversalVisited);
            }
            RemoveStaleVisualChildrenSnapshots(_visualChildrenSnapshots, _visualChildrenCurrentSources);
        }
        finally
        {
            _subscriptionTraversalVisited.Clear();
            _visualChildrenCurrentSources.Clear();
        }
    }

    private void SubscribeObject(object? source, HashSet<object> visited)
    {
        if (source == null || IsTerminalValue(source) || !visited.Add(source))
        {
            return;
        }

        SourceCapabilities caps = GetSourceCapabilities(source);
        if ((caps & SourceCapabilities.SubscriptionEventsMask) != 0 &&
            !_subscriptionsBySource.ContainsKey(source))
        {
            SubscribeInvalidationEvents(source, caps);
        }

        bool hasVisualState = false;
        PortableVisualState? fetchedVisualState = null;
        bool hasLayoutState = false;
        PortableVisualLayoutState? fetchedLayoutState = null;
        bool usedDirectReader = false;
        DirectWpfStateData directData = default;

        if ((caps & SourceCapabilities.DirectWpfUIElement) != 0 && s_readDirectWpfState != null)
        {
            s_readDirectWpfState(source, ref directData);
            usedDirectReader = true;
            bool hasExistingState = _visualStateSnapshots.TryGetValue(source, out var existingState);
            ResolveDirectLayoutClip(
                source,
                caps,
                in directData,
                hasExistingState,
                in existingState,
                out bool reuseLayoutClipKey,
                out object? resolvedLayoutClip);
            directData.LayoutClip = resolvedLayoutClip;
            if (BuildVisualStateSnapshotFromDirect(
                    in directData,
                    existingState.LayoutClip,
                    reuseLayoutClipKey,
                    existingState.SnappingGuidelinesX,
                    existingState.SnappingGuidelinesY,
                    out var snapshot))
            {
                _visualStateSnapshots[source] = snapshot;
            }
            else
            {
                _visualStateSnapshots.Remove(source);
            }
        }
        else
        {
            PortableVisualState? visualState = null;
            hasVisualState = (caps & SourceCapabilities.VisualState) != 0 &&
                TryGetPortableVisualState(source, out visualState);
            fetchedVisualState = hasVisualState ? visualState : null;

            PortableVisualLayoutState? layoutState = null;
            hasLayoutState = (caps & SourceCapabilities.VisualLayoutState) != 0 &&
                TryGetPortableVisualLayoutState(source, out layoutState);
            fetchedLayoutState = hasLayoutState ? layoutState : null;

            if ((hasVisualState || hasLayoutState) &&
                BuildVisualStateSnapshot(
                    hasVisualState,
                    fetchedVisualState,
                    hasLayoutState,
                    fetchedLayoutState,
                    _visualStateSnapshots.TryGetValue(source, out var existingState)
                        ? existingState.LayoutClip
                        : default,
                    out var snapshot))
            {
                _visualStateSnapshots[source] = snapshot;
            }
            else
            {
                _visualStateSnapshots.Remove(source);
            }
        }

        if ((caps & SourceCapabilities.VisualChildren) != 0)
        {
            CaptureVisualChildrenSnapshot(source);
        }

        if ((caps & SourceCapabilities.Enumerable) != 0 && source is IEnumerable collection)
        {
            var collectionState = new SubscribeDependencyState(this, visited);
            VisitCollectionItems(collection, ref collectionState, default(SubscribeDependencyVisitor));
        }

        if ((caps & SourceCapabilities.DependencyEdgesMask) != 0)
        {
            var dependencyState = new SubscribeDependencyState(this, visited);
            if (usedDirectReader)
            {
                VisitPortableDependenciesWithDirect(
                    source,
                    caps,
                    in directData,
                    skipVisualFreeRenderData: false,
                    subscribedRenderDataSources: _sourcesWithSubscribedRenderDataDeps,
                    ref dependencyState,
                    default(SubscribeDependencyVisitor));
            }
            else
            {
                VisitPortableDependenciesWithPreFetched(
                    source,
                    caps,
                    hasVisualState,
                    fetchedVisualState,
                    hasLayoutState,
                    fetchedLayoutState,
                    skipVisualFreeRenderData: false,
                    ref dependencyState,
                    default(SubscribeDependencyVisitor));
            }
        }
    }

    private void CaptureVisualStateSnapshot(object source)
    {
        if (TryReadVisualStateSnapshot(source, out var snapshot))
        {
            _visualStateSnapshots[source] = snapshot;
        }
    }

    private void CaptureVisualChildrenSnapshot(object source)
    {
        if (TryReadPortableVisualChildrenSnapshot(
                source,
                _visualChildrenSnapshots,
                _visualChildrenCurrentSources,
                out var snapshot))
        {
            _visualChildrenSnapshots[source] = snapshot;
        }
    }

    private static bool CollectVisualStateAndChildrenChanges(
        object root,
        Dictionary<object, VisualStateSnapshot> previousStates,
        Dictionary<object, object?[]> previousChildren,
        HashSet<object> currentChildrenSources,
        List<object> changedSources,
        HashSet<object> visited)
    {
        currentChildrenSources.Clear();
        visited.Clear();
        bool structureOrReferenceChanged = false;
        CaptureObjectVisualStateAndChildren(
            root,
            previousStates,
            previousChildren,
            currentChildrenSources,
            changedSources,
            visited,
            ref structureOrReferenceChanged);
        return structureOrReferenceChanged;
    }

    private static void CaptureObjectVisualStateAndChildren(
        object? source,
        Dictionary<object, VisualStateSnapshot> previousStates,
        Dictionary<object, object?[]> previousChildren,
        HashSet<object> currentChildrenSources,
        List<object> changedSources,
        HashSet<object> visited,
        ref bool structureOrReferenceChanged)
    {
        if (source == null || IsTerminalValue(source) || !visited.Add(source))
        {
            return;
        }

        SourceCapabilities caps = GetSourceCapabilities(source);
        if ((caps & SourceCapabilities.DependencyEdgesMask) == 0)
        {
            return;
        }

        bool hasPreviousState = previousStates.TryGetValue(source, out var previousState);
        bool hasPortableVisualState = false;
        PortableVisualState? fetchedVisualState = null;
        bool hasPortableLayoutState = false;
        PortableVisualLayoutState? fetchedLayoutState = null;
        bool usedDirectReader = false;
        DirectWpfStateData directData = default;
        VisualStateSnapshot snapshot;
        bool hasSnapshot;

        if ((caps & SourceCapabilities.DirectWpfUIElement) != 0 && s_readDirectWpfState != null)
        {
            s_readDirectWpfState(source, ref directData);
            usedDirectReader = true;
            ResolveDirectLayoutClip(
                source,
                caps,
                in directData,
                hasPreviousState,
                in previousState,
                out bool reuseLayoutClipKey,
                out object? resolvedLayoutClip);
            directData.LayoutClip = resolvedLayoutClip;
            hasSnapshot = BuildVisualStateSnapshotFromDirect(
                in directData,
                previousState.LayoutClip,
                reuseLayoutClipKey,
                previousState.SnappingGuidelinesX,
                previousState.SnappingGuidelinesY,
                out snapshot);
        }
        else if ((caps & (SourceCapabilities.VisualState | SourceCapabilities.VisualLayoutState)) != 0)
        {
            PortableVisualState? visualState = null;
            hasPortableVisualState = (caps & SourceCapabilities.VisualState) != 0 &&
                TryGetPortableVisualState(source, out visualState);
            fetchedVisualState = hasPortableVisualState ? visualState : null;

            PortableVisualLayoutState? layoutState = null;
            hasPortableLayoutState = (caps & SourceCapabilities.VisualLayoutState) != 0 &&
                TryGetPortableVisualLayoutState(source, out layoutState);
            fetchedLayoutState = hasPortableLayoutState ? layoutState : null;

            hasSnapshot = BuildVisualStateSnapshot(
                hasPortableVisualState,
                fetchedVisualState,
                hasPortableLayoutState,
                fetchedLayoutState,
                previousState.LayoutClip,
                out snapshot);
        }
        else
        {
            hasSnapshot = TryReadVisualStateSnapshot(source, out var fallbackSnapshot, previousState.LayoutClip);
            snapshot = fallbackSnapshot;
            // Keep exact contract helper shape: TryReadVisualStateSnapshot(source, out var snapshot, previousState.LayoutClip)
        }

        if (hasSnapshot)
        {
            if (!hasPreviousState || !previousState.Equals(snapshot))
            {
                changedSources.Add(source);
                if (!hasPreviousState || !previousState.HasSameReferenceDependencies(snapshot))
                {
                    structureOrReferenceChanged = true;
                }
                previousStates[source] = snapshot;
            }
        }
        else if (previousStates.ContainsKey(source))
        {
            changedSources.Add(source);
            structureOrReferenceChanged = true;
        }

        if ((caps & SourceCapabilities.VisualChildren) != 0 &&
            TryGetPortableVisualChildrenSource(source, out var visualChildrenSource, out var count))
        {
            currentChildrenSources.Add(source);
            if (!previousChildren.TryGetValue(source, out var previousSnapshot) ||
                !VisualChildrenSnapshotEquals(visualChildrenSource, count, previousSnapshot))
            {
                changedSources.Add(source);
                structureOrReferenceChanged = true;
            }
        }

        if ((caps & SourceCapabilities.Enumerable) != 0 && source is IEnumerable collection)
        {
            var collectionState = new CaptureVisualStateAndChildrenDependencyState(
                previousStates,
                previousChildren,
                currentChildrenSources,
                changedSources,
                visited,
                structureOrReferenceChanged);
            VisitCollectionItems(collection, ref collectionState, default(CaptureVisualStateAndChildrenDependencyVisitor));
            structureOrReferenceChanged = collectionState.StructureOrReferenceChanged;
        }

        var dependencyState = new CaptureVisualStateAndChildrenDependencyState(
            previousStates,
            previousChildren,
            currentChildrenSources,
            changedSources,
            visited,
            structureOrReferenceChanged);
        if (usedDirectReader)
        {
            VisitPortableDependenciesWithDirect(
                source,
                caps,
                in directData,
                skipVisualFreeRenderData: true,
                subscribedRenderDataSources: null,
                ref dependencyState,
                default(CaptureVisualStateAndChildrenDependencyVisitor));
        }
        else
        {
            VisitPortableDependenciesWithPreFetched(
                source,
                caps,
                hasPortableVisualState,
                fetchedVisualState,
                hasPortableLayoutState,
                fetchedLayoutState,
                skipVisualFreeRenderData: true,
                ref dependencyState,
                default(CaptureVisualStateAndChildrenDependencyVisitor));
        }
        structureOrReferenceChanged = dependencyState.StructureOrReferenceChanged;
    }

    private static void CollectTrackedDependencies(
        object? source,
        List<object> dependencies,
        HashSet<object> visited)
    {
        if (source == null || IsTerminalValue(source) || !visited.Add(source))
        {
            return;
        }

        dependencies.Add(source);

        if (source is IEnumerable collection)
        {
            var collectionState = new CollectTrackedDependencyState(dependencies, visited);
            VisitCollectionItems(collection, ref collectionState, default(CollectTrackedDependencyVisitor));
        }

        var dependencyState = new CollectTrackedDependencyState(dependencies, visited);
        VisitPortableDependencies(source, ref dependencyState, default(CollectTrackedDependencyVisitor));
    }

    private static bool RegisterTrackedDependencies(
        IWpfRetainedVisualBranchSink sink,
        object? source,
        HashSet<object> visited)
    {
        if (source == null || IsTerminalValue(source) || !visited.Add(source))
        {
            return false;
        }

        sink.RegisterVisualDependency(source);
        var registered = true;

        if (source is IEnumerable collection)
        {
            var collectionState = new RegisterTrackedDependencyState(sink, visited);
            VisitCollectionItems(collection, ref collectionState, default(RegisterTrackedDependencyVisitor));
            registered |= collectionState.Registered;
        }

        var dependencyState = new RegisterTrackedDependencyState(sink, visited);
        VisitPortableDependencies(source, ref dependencyState, default(RegisterTrackedDependencyVisitor));
        registered |= dependencyState.Registered;

        return registered;
    }

    private static void CollectRemovedVisualStateSources(
        Dictionary<object, VisualStateSnapshot> previous,
        HashSet<object> visited,
        List<object> changedSources)
    {
        var previousStateEnumerator = previous.GetEnumerator();
        while (previousStateEnumerator.MoveNext())
        {
            var snapshot = previousStateEnumerator.Current;
            if (!visited.Contains(snapshot.Key))
            {
                changedSources.Add(snapshot.Key);
            }
        }
    }

    private static void CollectRemovedVisualChildrenSources(
        Dictionary<object, object?[]> previous,
        HashSet<object> currentSources,
        List<object> changedSources)
    {
        var previousChildrenEnumerator = previous.GetEnumerator();
        while (previousChildrenEnumerator.MoveNext())
        {
            var snapshot = previousChildrenEnumerator.Current;
            if (!currentSources.Contains(snapshot.Key))
            {
                changedSources.Add(snapshot.Key);
            }
        }
    }

    private static bool TryReadVisualStateSnapshot(
        object source, out VisualStateSnapshot snapshot, WpfLayoutClipKey previousLayoutClip = default)
    {
        var hasPortableVisualState = TryGetPortableVisualState(source, out var visualState);
        var hasPortableLayoutState = TryGetPortableVisualLayoutState(source, out var layoutState);
        return BuildVisualStateSnapshot(
            hasPortableVisualState,
            hasPortableVisualState ? visualState : null,
            hasPortableLayoutState,
            hasPortableLayoutState ? layoutState : null,
            previousLayoutClip,
            out snapshot);
    }

    private static bool BuildVisualStateSnapshot(
        bool hasPortableVisualState,
        PortableVisualState? visualState,
        bool hasPortableLayoutState,
        PortableVisualLayoutState? layoutState,
        WpfLayoutClipKey previousLayoutClip,
        out VisualStateSnapshot snapshot)
    {
        var builder = new VisualStateSnapshotBuilder();

        if (hasPortableVisualState && visualState!.HasVisibility)
        {
            _ = WpfVisualVisibility.IsVisible(visualState);
            builder.SetVisibility(visualState.Visibility);
        }

        if (hasPortableVisualState && visualState!.HasOffset)
        {
            builder.SetOffset(visualState.Offset.X, visualState.Offset.Y);
        }

        if (hasPortableVisualState && visualState!.HasClip)
        {
            builder.SetClip(visualState.Clip);
        }

        if (hasPortableLayoutState && layoutState!.HasClipToBounds)
        {
            builder.SetClipToBounds(layoutState.ClipToBounds);
        }

        if (hasPortableLayoutState && layoutState!.HasLayoutClip)
        {
            builder.SetLayoutClip(layoutState.LayoutClip, previousLayoutClip);
        }

        if (hasPortableVisualState && visualState!.HasTransform)
        {
            builder.SetTransform(visualState.Transform);
        }

        if (hasPortableVisualState && visualState!.HasScrollableAreaClip)
        {
            var scrollClip = visualState.ScrollableAreaClip;
            builder.SetScrollableAreaClip(scrollClip.X, scrollClip.Y, scrollClip.Width, scrollClip.Height);
        }

        if (hasPortableVisualState && visualState!.HasOpacity)
        {
            builder.SetOpacity(visualState.Opacity);
        }

        if (hasPortableVisualState && visualState!.HasOpacityMask)
        {
            builder.SetOpacityMask(visualState.OpacityMask);
        }

        if (hasPortableVisualState)
        {
            if (visualState!.HasEffect)
            {
                builder.SetEffect(visualState.Effect);
            }

            if (visualState.HasBitmapEffect)
            {
                builder.SetBitmapEffect(visualState.BitmapEffect);
            }

            if (visualState.HasBitmapEffectInput)
            {
                builder.SetBitmapEffectInput(visualState.BitmapEffectInput);
            }

            if (visualState.HasCacheMode)
            {
                builder.SetCacheMode(visualState.CacheMode);
            }

            if (visualState.HasBitmapScalingMode)
            {
                builder.SetBitmapScalingMode(visualState.BitmapScalingMode);
            }

            if (visualState.HasEdgeMode)
            {
                builder.SetEdgeMode(visualState.EdgeMode);
            }

            if (visualState.HasClearTypeHint)
            {
                builder.SetClearTypeHint(visualState.ClearTypeHint);
            }

            if (visualState.HasTextRenderingMode)
            {
                builder.SetTextRenderingMode(visualState.TextRenderingMode);
            }

            if (visualState.HasTextHintingMode)
            {
                builder.SetTextHintingMode(visualState.TextHintingMode);
            }

            if (visualState.HasSnappingGuidelinesX)
            {
                builder.SetSnappingGuidelinesX(visualState.SnappingGuidelinesX);
            }

            if (visualState.HasSnappingGuidelinesY)
            {
                builder.SetSnappingGuidelinesY(visualState.SnappingGuidelinesY);
            }
        }

        if (hasPortableLayoutState && TryReadPortableRenderSize(layoutState!, out var width, out var height))
        {
            builder.SetRenderSize(width, height);
        }

        snapshot = builder.ToSnapshot();
        return builder.HasState;
    }

    private static bool BuildVisualStateSnapshotFromDirect(
        in DirectWpfStateData data,
        WpfLayoutClipKey previousLayoutClip,
        bool reusePreviousLayoutClipKey,
        double[]? previousGuidelinesX,
        double[]? previousGuidelinesY,
        out VisualStateSnapshot snapshot)
    {
        var builder = new VisualStateSnapshotBuilder();
        if (data.HasVisualState)
        {
            builder.SetVisibility(data.Visibility);
            builder.SetOffset(data.OffsetX, data.OffsetY);
            if (data.Clip != null) builder.SetClip(data.Clip);
            if (data.Transform != null) builder.SetTransform(data.Transform);
            if (data.HasScrollableAreaClip)
            {
                builder.SetScrollableAreaClip(data.ScrollClipX, data.ScrollClipY, data.ScrollClipWidth, data.ScrollClipHeight);
            }
            builder.SetOpacity(data.Opacity);
            if (data.OpacityMask != null) builder.SetOpacityMask(data.OpacityMask);
            if (data.Effect != null) builder.SetEffect(data.Effect);
            if (data.BitmapEffect != null) builder.SetBitmapEffect(data.BitmapEffect);
            if (data.BitmapEffectInput != null) builder.SetBitmapEffectInput(data.BitmapEffectInput);
            if (data.CacheMode != null) builder.SetCacheMode(data.CacheMode);
            if (data.BitmapScalingMode != null) builder.SetBitmapScalingMode(data.BitmapScalingMode);
            if (data.EdgeMode != null) builder.SetEdgeMode(data.EdgeMode);
            if (data.ClearTypeHint != null) builder.SetClearTypeHint(data.ClearTypeHint);
            if (data.TextRenderingMode != null) builder.SetTextRenderingMode(data.TextRenderingMode);
            if (data.TextHintingMode != null) builder.SetTextHintingMode(data.TextHintingMode);
            if (data.GuidelinesX != null && data.GuidelinesX.Count > 0)
            {
                builder.SetSnappingGuidelinesX(CopyOrReuseGuidelines(data.GuidelinesX, previousGuidelinesX));
            }
            if (data.GuidelinesY != null && data.GuidelinesY.Count > 0)
            {
                builder.SetSnappingGuidelinesY(CopyOrReuseGuidelines(data.GuidelinesY, previousGuidelinesY));
            }
        }

        if (data.HasLayoutState)
        {
            builder.SetClipToBounds(data.ClipToBounds);
            if (reusePreviousLayoutClipKey)
            {
                builder.SetCapturedLayoutClip(previousLayoutClip);
            }
            else if (data.LayoutClip != null)
            {
                builder.SetLayoutClip(data.LayoutClip, previousLayoutClip);
            }
            builder.SetRenderSize(data.RenderWidth, data.RenderHeight);
        }

        snapshot = builder.ToSnapshot();
        return builder.HasState;
    }

    private static double[] CopyOrReuseGuidelines(IList<double> current, double[]? previous)
    {
        int count = current.Count;
        if (previous != null && previous.Length == count)
        {
            bool same = true;
            for (int i = 0; i < count; i++)
            {
                if (!previous[i].Equals(current[i]))
                {
                    same = false;
                    break;
                }
            }
            if (same)
            {
                return previous;
            }
        }

        var copy = new double[count];
        for (int i = 0; i < count; i++)
        {
            copy[i] = current[i];
        }
        return copy;
    }

    private static bool TryGetPortableVisualState(object source, out PortableVisualState state)
    {
        if (source is PortableVisualStateSource visualStateSource
            && visualStateSource.TryGetPortableVisualState(out state))
        {
            return true;
        }

        state = null!;
        return false;
    }

    private static bool TryGetPortableVisualLayoutState(object source, out PortableVisualLayoutState state)
    {
        if (source is PortableVisualLayoutStateSource visualLayoutSource
            && visualLayoutSource.TryGetPortableVisualLayoutState(out state))
        {
            return true;
        }

        state = null!;
        return false;
    }

    private static bool TryReadPortableVisualChildrenSnapshot(
        object source,
        Dictionary<object, object?[]> previousSnapshots,
        HashSet<object> currentSources,
        out object?[] children)
    {
        children = Array.Empty<object?>();
        if (!TryGetPortableVisualChildrenSource(source, out var visualChildrenSource, out var count))
        {
            return false;
        }

        currentSources.Add(source);
        if (previousSnapshots.TryGetValue(source, out var previousSnapshot) &&
            VisualChildrenSnapshotEquals(visualChildrenSource, count, previousSnapshot))
        {
            children = previousSnapshot;
            return true;
        }

        if (count == 0)
        {
            return true;
        }

        children = new object?[count];
        for (var i = 0; i < count; i++)
        {
            children[i] = TryGetPortableVisualChild(visualChildrenSource, i);
        }

        return true;
    }

    private static void RemoveStaleVisualChildrenSnapshots(
        Dictionary<object, object?[]> snapshots,
        HashSet<object> currentSources)
    {
        if (snapshots.Count == 0)
        {
            return;
        }

        object[]? staleSources = null;
        var staleSourceCount = 0;
        try
        {
            var snapshotEnumerator = snapshots.GetEnumerator();
            while (snapshotEnumerator.MoveNext())
            {
                var snapshot = snapshotEnumerator.Current;
                if (!currentSources.Contains(snapshot.Key))
                {
                    WpfPooledRemovalBuffer.Add(
                        ref staleSources,
                        ref staleSourceCount,
                        snapshots.Count,
                        snapshot.Key);
                }
            }

            for (var i = 0; i < staleSourceCount; i++)
            {
                snapshots.Remove(staleSources![i]);
            }
        }
        finally
        {
            WpfPooledRemovalBuffer.Return(staleSources, staleSourceCount);
        }
    }

    private static bool TryGetPortableVisualChildrenSource(
        object source,
        out PortableVisualChildrenSource visualChildrenSource,
        out int count)
    {
        if (source is PortableVisualChildrenSource sourceVisualChildrenSource &&
            sourceVisualChildrenSource.TryGetPortableVisualChildCount(out count) &&
            count >= 0)
        {
            visualChildrenSource = sourceVisualChildrenSource;
            return true;
        }

        visualChildrenSource = null!;
        count = 0;
        return false;
    }

    private static object? TryGetPortableVisualChild(PortableVisualChildrenSource visualChildrenSource, int index)
    {
        try
        {
            return visualChildrenSource.TryGetPortableVisualChild(index, out var child) ? child : null;
        }
        catch (ArgumentOutOfRangeException)
        {
            return null;
        }
        catch (InvalidOperationException)
        {
            return null;
        }
    }

    private static bool VisualChildrenSnapshotEquals(
        PortableVisualChildrenSource visualChildrenSource,
        int count,
        object?[] previous)
    {
        if (previous.Length != count)
        {
            return false;
        }

        for (var i = 0; i < count; i++)
        {
            if (!ReferenceEquals(previous[i], TryGetPortableVisualChild(visualChildrenSource, i)))
            {
                return false;
            }
        }

        return true;
    }

    private static bool TryReadPortableRenderSize(
        PortableVisualLayoutState state,
        out double width,
        out double height)
    {
        if (state.HasRenderSize)
        {
            width = state.RenderSize.Width;
            height = state.RenderSize.Height;
            return true;
        }

        width = 0;
        height = 0;
        return false;
    }

    private void SubscribeInvalidationEvents(object source, SourceCapabilities caps)
    {
        SourceSubscriptionEntry? entry = null;

        if ((caps & SourceCapabilities.InvalidationSource) != 0 && source is PortableInvalidationSource invalidationSource)
        {
            var handlerTarget = new SourceInvalidationHandler(this, source);
            EventHandler handler = handlerTarget.OnInvalidated;
            if (invalidationSource.TrySubscribeInvalidated(handler, out var subscription))
            {
                (entry ??= new SourceSubscriptionEntry()).Add(InvalidationSubscription.ForDisposable(subscription));
                _subscriptionCount++;
            }
        }
        else if ((caps & SourceCapabilities.TextureSource) != 0 && source is IProGpuInvalidatingTextureSource textureSource)
        {
            var handlerTarget = new SourceInvalidationHandler(this, source);
            EventHandler handler = handlerTarget.OnInvalidated;
            textureSource.TextureChanged += handler;
            (entry ??= new SourceSubscriptionEntry()).Add(InvalidationSubscription.ForDisposable(
                new ProGpuTextureInvalidationSubscription(
                    textureSource,
                    handler)));
            _subscriptionCount++;
        }

        if ((caps & SourceCapabilities.NotifyPropertyChanged) != 0 && source is INotifyPropertyChanged propertyChanged)
        {
            var handlerTarget = new PropertyChangedInvalidationHandler(this, source);
            PropertyChangedEventHandler handler = handlerTarget.OnPropertyChanged;
            if (TrySubscribePropertyChanged(propertyChanged, handler))
            {
                (entry ??= new SourceSubscriptionEntry()).Add(InvalidationSubscription.ForPropertyChanged(propertyChanged, handler));
                _subscriptionCount++;
            }
        }

        if ((caps & SourceCapabilities.NotifyCollectionChanged) != 0 && source is INotifyCollectionChanged collectionChanged)
        {
            var handlerTarget = new CollectionChangedInvalidationHandler(this, source);
            NotifyCollectionChangedEventHandler handler = handlerTarget.OnCollectionChanged;
            if (TrySubscribeCollectionChanged(collectionChanged, handler))
            {
                (entry ??= new SourceSubscriptionEntry()).Add(InvalidationSubscription.ForCollectionChanged(collectionChanged, handler));
                _subscriptionCount++;
            }
        }

        if (entry != null)
        {
            _subscriptionsBySource[source] = entry;
        }
    }

    private static bool TrySubscribePropertyChanged(
        INotifyPropertyChanged source,
        PropertyChangedEventHandler handler)
    {
        try
        {
            source.PropertyChanged += handler;
            return true;
        }
        catch (Exception exception) when (IsExpectedInvalidationSubscriptionException(exception))
        {
            return false;
        }
    }

    private static bool TryUnsubscribePropertyChanged(
        INotifyPropertyChanged source,
        PropertyChangedEventHandler handler)
    {
        try
        {
            source.PropertyChanged -= handler;
            return true;
        }
        catch (Exception exception) when (IsExpectedInvalidationSubscriptionException(exception))
        {
            return false;
        }
    }

    private static bool TrySubscribeCollectionChanged(
        INotifyCollectionChanged source,
        NotifyCollectionChangedEventHandler handler)
    {
        try
        {
            source.CollectionChanged += handler;
            return true;
        }
        catch (Exception exception) when (IsExpectedInvalidationSubscriptionException(exception))
        {
            return false;
        }
    }

    private static bool TryUnsubscribeCollectionChanged(
        INotifyCollectionChanged source,
        NotifyCollectionChangedEventHandler handler)
    {
        try
        {
            source.CollectionChanged -= handler;
            return true;
        }
        catch (Exception exception) when (IsExpectedInvalidationSubscriptionException(exception))
        {
            return false;
        }
    }

    private static bool TryDisposeInvalidationSubscription(IDisposable subscription)
    {
        try
        {
            subscription.Dispose();
            return true;
        }
        catch (InvalidOperationException)
        {
        }
        catch (ArgumentException)
        {
        }
        catch (MethodAccessException)
        {
        }
        catch (NotSupportedException)
        {
        }

        return false;
    }

    private static bool IsExpectedInvalidationSubscriptionException(Exception exception)
    {
        return exception is InvalidOperationException
            or ArgumentException
            or MethodAccessException
            or NotSupportedException;
    }

    private static void VisitPortableDependencies<TState, TVisitor>(
        object source,
        ref TState state,
        TVisitor visitor)
        where TVisitor : struct, IPortableDependencyVisitor<TState>
    {
        SourceCapabilities caps = GetSourceCapabilities(source);
        if ((caps & SourceCapabilities.DependencyEdgesMask) == 0)
        {
            return;
        }

        PortableVisualState? visualState = null;
        bool hasVisualState = (caps & SourceCapabilities.VisualState) != 0 &&
            source is PortableVisualStateSource visualStateSource &&
            visualStateSource.TryGetPortableVisualState(out visualState);
        PortableVisualLayoutState? layoutState = null;
        bool hasLayoutState = (caps & SourceCapabilities.VisualLayoutState) != 0 &&
            source is PortableVisualLayoutStateSource visualLayoutSource &&
            visualLayoutSource.TryGetPortableVisualLayoutState(out layoutState);
        VisitPortableDependenciesWithPreFetched(
            source,
            caps,
            hasVisualState,
            hasVisualState ? visualState : null,
            hasLayoutState,
            hasLayoutState ? layoutState : null,
            skipVisualFreeRenderData: false,
            ref state,
            visitor);
    }

    private static void VisitPortableDependenciesWithDirect<TState, TVisitor>(
        object source,
        SourceCapabilities caps,
        in DirectWpfStateData directData,
        bool skipVisualFreeRenderData,
        HashSet<object>? subscribedRenderDataSources,
        ref TState state,
        TVisitor visitor)
        where TVisitor : struct, IPortableDependencyVisitor<TState>
    {
        if ((caps & SourceCapabilities.DrawingContent) != 0 &&
            source is PortableDrawingContentSource drawingContentSource
            && drawingContentSource.TryGetPortableDrawingContent(out var drawingContent)
            && drawingContent != null)
        {
            VisitPortableDependency(ref state, visitor, drawingContent);
        }

        if ((caps & SourceCapabilities.VisualChildren) != 0 &&
            TryGetPortableVisualChildrenSource(source, out var visualChildrenSource, out var visualChildrenCount))
        {
            for (var i = 0; i < visualChildrenCount; i++)
            {
                VisitPortableDependency(ref state, visitor, TryGetPortableVisualChild(visualChildrenSource, i));
            }
        }

        if (directData.Transform != null) VisitPortableDependency(ref state, visitor, directData.Transform);
        if (directData.Clip != null) VisitPortableDependency(ref state, visitor, directData.Clip);
        if (directData.OpacityMask != null) VisitPortableDependency(ref state, visitor, directData.OpacityMask);
        if (directData.Effect != null) VisitPortableDependency(ref state, visitor, directData.Effect);
        if (directData.BitmapEffect != null) VisitPortableDependency(ref state, visitor, directData.BitmapEffect);
        if (directData.BitmapEffectInput != null) VisitPortableDependency(ref state, visitor, directData.BitmapEffectInput);
        if (directData.CacheMode != null) VisitPortableDependency(ref state, visitor, directData.CacheMode);
        // For standard FrameworkElement, LayoutClip is either identical to VisualClip (already visited above)
        // or an ephemeral unreferenced RectangleGeometry allocated by LayoutInformation.GetLayoutClip.
        if (directData.LayoutClip != null &&
            (caps & SourceCapabilities.DirectWpfStandardLayoutClip) == 0 &&
            !ReferenceEquals(directData.LayoutClip, directData.Clip))
        {
            VisitPortableDependency(ref state, visitor, directData.LayoutClip);
        }

        if ((caps & SourceCapabilities.RenderData) != 0 &&
            source is PortableRenderDataSource renderDataSource
            && renderDataSource.TryGetPortableRenderDataSnapshot(out var renderDataSnapshot))
        {
            bool shouldVisit = skipVisualFreeRenderData
                ? RenderDataHasVisualEdges(renderDataSnapshot)
                : RenderDataHasSubscribableOrVisualDeps(renderDataSnapshot);
            if (shouldVisit)
            {
                subscribedRenderDataSources?.Add(source);
                for (var i = 0; i < renderDataSnapshot.DependentResources.Count; i++)
                {
                    VisitPortableDependency(ref state, visitor, renderDataSnapshot.DependentResources[i]);
                }
            }
        }
    }

    private static void VisitPortableDependenciesWithPreFetched<TState, TVisitor>(
        object source,
        SourceCapabilities caps,
        bool hasVisualState,
        PortableVisualState? visualState,
        bool hasLayoutState,
        PortableVisualLayoutState? layoutState,
        bool skipVisualFreeRenderData,
        ref TState state,
        TVisitor visitor)
        where TVisitor : struct, IPortableDependencyVisitor<TState>
    {
        if ((caps & SourceCapabilities.PenState) != 0 &&
            source is global::ProGPU.Wpf.Interop.IPortablePenStateSource penSource
            && penSource.TryGetPortablePenState(out var penState))
        {
            VisitPortableDependency(ref state, visitor, penState.Brush);
        }

        if ((caps & SourceCapabilities.DrawingContent) != 0 &&
            source is PortableDrawingContentSource drawingContentSource
            && drawingContentSource.TryGetPortableDrawingContent(out var drawingContent)
            && drawingContent != null)
        {
            VisitPortableDependency(ref state, visitor, drawingContent);
        }

        if ((caps & SourceCapabilities.DrawingImage) != 0 &&
            source is PortableDrawingImageSource drawingImageSource
            && drawingImageSource.TryGetPortableDrawingImage(out var drawingImageContent)
            && drawingImageContent != null)
        {
            VisitPortableDependency(ref state, visitor, drawingImageContent);
        }

        if ((caps & SourceCapabilities.NativeImage) != 0 &&
            source is PortableNativeImageSource nativeImageSource
            && nativeImageSource.TryGetPortableNativeImage(out var nativeImage)
            && nativeImage != null)
        {
            VisitPortableDependency(ref state, visitor, nativeImage);
        }

        if ((caps & SourceCapabilities.RenderData) != 0 &&
            source is PortableRenderDataSource renderDataSource
            && renderDataSource.TryGetPortableRenderDataSnapshot(out var renderDataSnapshot)
            && (!skipVisualFreeRenderData || RenderDataHasVisualEdges(renderDataSnapshot)))
        {
            for (var i = 0; i < renderDataSnapshot.DependentResources.Count; i++)
            {
                VisitPortableDependency(ref state, visitor, renderDataSnapshot.DependentResources[i]);
            }
        }

        if ((caps & SourceCapabilities.VisualChildren) != 0 &&
            TryGetPortableVisualChildrenSource(source, out var visualChildrenSource, out var visualChildrenCount))
        {
            for (var i = 0; i < visualChildrenCount; i++)
            {
                VisitPortableDependency(ref state, visitor, TryGetPortableVisualChild(visualChildrenSource, i));
            }
        }

        if (hasVisualState && visualState != null)
        {
            if (visualState.HasTransform)
            {
                VisitPortableDependency(ref state, visitor, visualState.Transform);
            }

            if (visualState.HasClip)
            {
                VisitPortableDependency(ref state, visitor, visualState.Clip);
            }

            if (visualState.HasOpacityMask)
            {
                VisitPortableDependency(ref state, visitor, visualState.OpacityMask);
            }

            if (visualState.HasEffect)
            {
                VisitPortableDependency(ref state, visitor, visualState.Effect);
            }

            if (visualState.HasBitmapEffect)
            {
                VisitPortableDependency(ref state, visitor, visualState.BitmapEffect);
            }

            if (visualState.HasBitmapEffectInput)
            {
                VisitPortableDependency(ref state, visitor, visualState.BitmapEffectInput);
            }

            if (visualState.HasCacheMode)
            {
                VisitPortableDependency(ref state, visitor, visualState.CacheMode);
            }
        }

        if (hasLayoutState && layoutState != null && layoutState.HasLayoutClip)
        {
            VisitPortableDependency(ref state, visitor, layoutState.LayoutClip);
        }

        if ((caps & SourceCapabilities.GeometryDrawing) != 0 &&
            source is PortableGeometryDrawingStateSource geometryDrawingSource
            && geometryDrawingSource.TryGetPortableGeometryDrawingState(out var geometryDrawingState))
        {
            if (geometryDrawingState.HasGeometry)
            {
                VisitPortableDependency(ref state, visitor, geometryDrawingState.Geometry);
            }

            if (geometryDrawingState.HasBrush)
            {
                VisitPortableDependency(ref state, visitor, geometryDrawingState.Brush);
            }

            if (geometryDrawingState.HasPen)
            {
                VisitPortableDependency(ref state, visitor, geometryDrawingState.Pen);
            }
        }

        if ((caps & SourceCapabilities.ImageDrawing) != 0 &&
            source is PortableImageDrawingStateSource imageDrawingSource
            && imageDrawingSource.TryGetPortableImageDrawingState(out var imageDrawingState)
            && imageDrawingState.HasImageSource)
        {
            VisitPortableDependency(ref state, visitor, imageDrawingState.ImageSource);
        }

        if ((caps & SourceCapabilities.GlyphRunDrawing) != 0 &&
            source is PortableGlyphRunDrawingStateSource glyphRunDrawingSource
            && glyphRunDrawingSource.TryGetPortableGlyphRunDrawingState(out var glyphRunDrawingState))
        {
            if (glyphRunDrawingState.HasGlyphRun)
            {
                VisitPortableDependency(ref state, visitor, glyphRunDrawingState.GlyphRun);
            }

            if (glyphRunDrawingState.HasForegroundBrush)
            {
                VisitPortableDependency(ref state, visitor, glyphRunDrawingState.ForegroundBrush);
            }
        }

        if ((caps & SourceCapabilities.DrawingGroup) != 0 &&
            source is PortableDrawingGroupStateSource drawingGroupSource
            && drawingGroupSource.TryGetPortableDrawingGroupState(out var drawingGroupState))
        {
            if (drawingGroupState.HasTransform)
            {
                VisitPortableDependency(ref state, visitor, drawingGroupState.Transform);
            }

            if (drawingGroupState.HasClipGeometry)
            {
                VisitPortableDependency(ref state, visitor, drawingGroupState.ClipGeometry);
            }

            if (drawingGroupState.HasOpacityMask)
            {
                VisitPortableDependency(ref state, visitor, drawingGroupState.OpacityMask);
            }

            if (drawingGroupState.HasGuidelineSet)
            {
                VisitPortableDependency(ref state, visitor, drawingGroupState.GuidelineSet);
            }

            if (drawingGroupState.HasEffect)
            {
                VisitPortableDependency(ref state, visitor, drawingGroupState.Effect);
            }

            if (drawingGroupState.HasBitmapEffect)
            {
                VisitPortableDependency(ref state, visitor, drawingGroupState.BitmapEffect);
            }

            if (drawingGroupState.HasBitmapEffectInput)
            {
                VisitPortableDependency(ref state, visitor, drawingGroupState.BitmapEffectInput);
            }

            if (drawingGroupState.HasCacheMode)
            {
                VisitPortableDependency(ref state, visitor, drawingGroupState.CacheMode);
            }

            VisitPortableDrawingGroupChildren(ref state, visitor, source, drawingGroupState);
        }

        if ((caps & SourceCapabilities.BitmapCacheBrush) != 0 &&
            source is PortableBitmapCacheBrushSource cacheBrushSource
            && cacheBrushSource.TryGetPortableBitmapCacheBrush(out var cacheBrush))
        {
            VisitPortableDependency(ref state, visitor, cacheBrush.InternalTarget);
            VisitPortableDependency(ref state, visitor, cacheBrush.BitmapCache);
        }

        if ((caps & SourceCapabilities.TileBrush) != 0 &&
            source is PortableTileBrushSource tileBrushSource
            && tileBrushSource.TryGetPortableTileBrush(out var tileBrush))
        {
            VisitPortableDependency(ref state, visitor, tileBrush.Content);
        }

        if ((caps & SourceCapabilities.ShaderEffect) != 0 &&
            source is PortableShaderEffectSource shaderEffectSource
            && shaderEffectSource.TryGetPortableShaderEffect(out var shaderEffect))
        {
            VisitPortableDependency(ref state, visitor, shaderEffect.PixelShader?.Source);
            var samplers = shaderEffect.Samplers;
            for (var i = 0; i < samplers.Length; i++)
            {
                var sampler = samplers[i];
                if (sampler.Kind == PortableShaderSamplerKind.Brush)
                {
                    VisitPortableDependency(ref state, visitor, sampler.Brush);
                }
                else if (sampler.Kind == PortableShaderSamplerKind.ImageSource)
                {
                    VisitPortableDependency(ref state, visitor, sampler.Brush);
                    VisitPortableDependency(ref state, visitor, sampler.ImageSource);
                }
            }
        }
    }

    private static void VisitPortableDrawingGroupChildren<TState, TVisitor>(
        ref TState state,
        TVisitor visitor,
        object source,
        PortableDrawingGroupState drawingGroupState)
        where TVisitor : struct, IPortableDependencyVisitor<TState>
    {
        if (source is PortableDrawingGroupChildrenSource childrenSource
            && childrenSource.TryGetPortableDrawingGroupChildCount(out var count)
            && count > 0)
        {
            for (var i = 0; i < count; i++)
            {
                if (childrenSource.TryGetPortableDrawingGroupChild(i, out var child))
                {
                    VisitPortableDependency(ref state, visitor, child);
                }
            }

            return;
        }

        var children = drawingGroupState.Children;
        for (var i = 0; i < children.Length; i++)
        {
            VisitPortableDependency(ref state, visitor, children[i]);
        }
    }

    private static void VisitPortableDependency<TState, TVisitor>(
        ref TState state,
        TVisitor visitor,
        object? dependency)
        where TVisitor : struct, IPortableDependencyVisitor<TState>
    {
        if (dependency != null)
        {
            visitor.Visit(ref state, dependency);
        }
    }

    private static void VisitCollectionItems<TState, TVisitor>(
        IEnumerable collection,
        ref TState state,
        TVisitor visitor)
        where TVisitor : struct, ICollectionItemVisitor<TState>
    {
        if (collection is IList list)
        {
            for (var i = 0; i < list.Count; i++)
            {
                visitor.Visit(ref state, list[i]);
            }

            return;
        }

        if (collection is IReadOnlyList<object?> objectList)
        {
            for (var i = 0; i < objectList.Count; i++)
            {
                visitor.Visit(ref state, objectList[i]);
            }

            return;
        }

        var enumerator = collection.GetEnumerator();
        try
        {
            while (enumerator.MoveNext())
            {
                visitor.Visit(ref state, enumerator.Current);
            }
        }
        finally
        {
            if (enumerator is IDisposable disposable)
            {
                disposable.Dispose();
            }
        }
    }

    private interface IPortableDependencyVisitor<TState>
    {
        void Visit(ref TState state, object? dependency);
    }

    private interface ICollectionItemVisitor<TState>
    {
        void Visit(ref TState state, object? item);
    }

    private readonly struct SubscribeDependencyState
    {
        public SubscribeDependencyState(WpfVisualInvalidationTracker tracker, HashSet<object> visited)
        {
            Tracker = tracker;
            Visited = visited;
        }

        public WpfVisualInvalidationTracker Tracker { get; }

        public HashSet<object> Visited { get; }
    }

    private readonly struct SubscribeDependencyVisitor :
        IPortableDependencyVisitor<SubscribeDependencyState>,
        ICollectionItemVisitor<SubscribeDependencyState>
    {
        public void Visit(ref SubscribeDependencyState state, object? dependency)
        {
            state.Tracker.SubscribeObject(dependency, state.Visited);
        }
    }

    private struct CaptureVisualStateAndChildrenDependencyState
    {
        public CaptureVisualStateAndChildrenDependencyState(
            Dictionary<object, VisualStateSnapshot> snapshots,
            Dictionary<object, object?[]> previousChildren,
            HashSet<object> currentChildrenSources,
            List<object> changedSources,
            HashSet<object> visited,
            bool structureOrReferenceChanged)
        {
            Snapshots = snapshots;
            PreviousChildren = previousChildren;
            CurrentChildrenSources = currentChildrenSources;
            ChangedSources = changedSources;
            Visited = visited;
            StructureOrReferenceChanged = structureOrReferenceChanged;
        }

        public Dictionary<object, VisualStateSnapshot> Snapshots { get; }

        public Dictionary<object, object?[]> PreviousChildren { get; }

        public HashSet<object> CurrentChildrenSources { get; }

        public List<object> ChangedSources { get; }

        public HashSet<object> Visited { get; }

        public bool StructureOrReferenceChanged;
    }

    private readonly struct CaptureVisualStateAndChildrenDependencyVisitor :
        IPortableDependencyVisitor<CaptureVisualStateAndChildrenDependencyState>,
        ICollectionItemVisitor<CaptureVisualStateAndChildrenDependencyState>
    {
        public void Visit(ref CaptureVisualStateAndChildrenDependencyState state, object? dependency)
        {
            CaptureObjectVisualStateAndChildren(
                dependency,
                state.Snapshots,
                state.PreviousChildren,
                state.CurrentChildrenSources,
                state.ChangedSources,
                state.Visited,
                ref state.StructureOrReferenceChanged);
        }
    }

    private readonly struct CollectTrackedDependencyState
    {
        public CollectTrackedDependencyState(List<object> dependencies, HashSet<object> visited)
        {
            Dependencies = dependencies;
            Visited = visited;
        }

        public List<object> Dependencies { get; }

        public HashSet<object> Visited { get; }
    }

    private readonly struct CollectTrackedDependencyVisitor :
        IPortableDependencyVisitor<CollectTrackedDependencyState>,
        ICollectionItemVisitor<CollectTrackedDependencyState>
    {
        public void Visit(ref CollectTrackedDependencyState state, object? dependency)
        {
            CollectTrackedDependencies(dependency, state.Dependencies, state.Visited);
        }
    }

    private struct RegisterTrackedDependencyState
    {
        public RegisterTrackedDependencyState(IWpfRetainedVisualBranchSink sink, HashSet<object> visited)
        {
            Sink = sink;
            Visited = visited;
            Registered = false;
        }

        public IWpfRetainedVisualBranchSink Sink { get; }

        public HashSet<object> Visited { get; }

        public bool Registered { get; set; }
    }

    private readonly struct RegisterTrackedDependencyVisitor :
        IPortableDependencyVisitor<RegisterTrackedDependencyState>,
        ICollectionItemVisitor<RegisterTrackedDependencyState>
    {
        public void Visit(ref RegisterTrackedDependencyState state, object? dependency)
        {
            state.Registered |= RegisterTrackedDependencies(state.Sink, dependency, state.Visited);
        }
    }

    private static bool IsTerminalValue(object value)
    {
        return value is string
            or bool
            or byte
            or sbyte
            or short
            or ushort
            or int
            or uint
            or long
            or ulong
            or char
            or float
            or double
            or decimal
            or DateTime
            or TimeSpan
            or Guid
            or IntPtr
            or UIntPtr
            or Enum;
    }

    private readonly struct VisualStateSnapshot : IEquatable<VisualStateSnapshot>
    {
        public VisualStateSnapshot(
            bool hasOffset,
            double offsetX,
            double offsetY,
            bool hasClipProperty,
            object? clipReference,
            bool hasClipToBounds,
            bool clipToBounds,
            bool hasLayoutClipProperty,
            WpfLayoutClipKey layoutClip,
            bool hasTransformProperty,
            object? transformReference,
            bool hasScrollableAreaClipProperty,
            bool hasScrollableAreaClipRect,
            double scrollClipX,
            double scrollClipY,
            double scrollClipWidth,
            double scrollClipHeight,
            bool hasOpacity,
            double opacity,
            bool hasOpacityMaskProperty,
            object? opacityMaskReference,
            bool hasEffectProperty,
            object? effectReference,
            bool hasBitmapEffectProperty,
            object? bitmapEffectReference,
            bool hasBitmapEffectInputProperty,
            object? bitmapEffectInputReference,
            bool hasCacheModeProperty,
            object? cacheModeReference,
            bool hasBitmapScalingMode,
            object? bitmapScalingMode,
            bool hasEdgeMode,
            object? edgeMode,
            bool hasClearTypeHint,
            object? clearTypeHint,
            bool hasTextRenderingMode,
            object? textRenderingMode,
            bool hasTextHintingMode,
            object? textHintingMode,
            bool hasSnappingGuidelinesX,
            double[]? snappingGuidelinesX,
            bool hasSnappingGuidelinesY,
            double[]? snappingGuidelinesY,
            bool hasRenderSize,
            double renderWidth,
            double renderHeight,
            global::ProGPU.Wpf.Interop.PortableVisualVisibility? visibility)
        {
            HasOffset = hasOffset;
            Visibility = visibility;
            OffsetX = offsetX;
            OffsetY = offsetY;
            HasClipProperty = hasClipProperty;
            ClipReference = clipReference;
            HasClipToBounds = hasClipToBounds;
            ClipToBounds = clipToBounds;
            HasLayoutClipProperty = hasLayoutClipProperty;
            LayoutClip = layoutClip;
            HasTransformProperty = hasTransformProperty;
            TransformReference = transformReference;
            HasScrollableAreaClipProperty = hasScrollableAreaClipProperty;
            HasScrollableAreaClipRect = hasScrollableAreaClipRect;
            ScrollClipX = scrollClipX;
            ScrollClipY = scrollClipY;
            ScrollClipWidth = scrollClipWidth;
            ScrollClipHeight = scrollClipHeight;
            HasOpacity = hasOpacity;
            Opacity = opacity;
            HasOpacityMaskProperty = hasOpacityMaskProperty;
            OpacityMaskReference = opacityMaskReference;
            HasEffectProperty = hasEffectProperty;
            EffectReference = effectReference;
            HasBitmapEffectProperty = hasBitmapEffectProperty;
            BitmapEffectReference = bitmapEffectReference;
            HasBitmapEffectInputProperty = hasBitmapEffectInputProperty;
            BitmapEffectInputReference = bitmapEffectInputReference;
            HasCacheModeProperty = hasCacheModeProperty;
            CacheModeReference = cacheModeReference;
            HasBitmapScalingMode = hasBitmapScalingMode;
            BitmapScalingMode = bitmapScalingMode;
            HasEdgeMode = hasEdgeMode;
            EdgeMode = edgeMode;
            HasClearTypeHint = hasClearTypeHint;
            ClearTypeHint = clearTypeHint;
            HasTextRenderingMode = hasTextRenderingMode;
            TextRenderingMode = textRenderingMode;
            HasTextHintingMode = hasTextHintingMode;
            TextHintingMode = textHintingMode;
            HasSnappingGuidelinesX = hasSnappingGuidelinesX;
            SnappingGuidelinesX = snappingGuidelinesX ?? Array.Empty<double>();
            HasSnappingGuidelinesY = hasSnappingGuidelinesY;
            SnappingGuidelinesY = snappingGuidelinesY ?? Array.Empty<double>();
            HasRenderSize = hasRenderSize;
            RenderWidth = renderWidth;
            RenderHeight = renderHeight;
        }

        private bool HasOffset { get; }

        private double OffsetX { get; }

        private double OffsetY { get; }

        private bool HasClipProperty { get; }

        public object? ClipReference { get; }

        private bool HasClipToBounds { get; }

        public bool ClipToBounds { get; }

        public bool HasLayoutClipProperty { get; }

        public WpfLayoutClipKey LayoutClip { get; }

        private bool HasTransformProperty { get; }

        private object? TransformReference { get; }

        private bool HasScrollableAreaClipProperty { get; }

        private bool HasScrollableAreaClipRect { get; }

        private double ScrollClipX { get; }

        private double ScrollClipY { get; }

        private double ScrollClipWidth { get; }

        private double ScrollClipHeight { get; }

        private bool HasOpacity { get; }

        private global::ProGPU.Wpf.Interop.PortableVisualVisibility? Visibility { get; }

        private double Opacity { get; }

        private bool HasOpacityMaskProperty { get; }

        private object? OpacityMaskReference { get; }

        private bool HasEffectProperty { get; }

        private object? EffectReference { get; }

        private bool HasBitmapEffectProperty { get; }

        private object? BitmapEffectReference { get; }

        private bool HasBitmapEffectInputProperty { get; }

        private object? BitmapEffectInputReference { get; }

        private bool HasCacheModeProperty { get; }

        private object? CacheModeReference { get; }

        private bool HasBitmapScalingMode { get; }

        private object? BitmapScalingMode { get; }

        private bool HasEdgeMode { get; }

        private object? EdgeMode { get; }

        private bool HasClearTypeHint { get; }

        private object? ClearTypeHint { get; }

        private bool HasTextRenderingMode { get; }

        private object? TextRenderingMode { get; }

        private bool HasTextHintingMode { get; }

        private object? TextHintingMode { get; }

        private bool HasSnappingGuidelinesX { get; }

        public double[] SnappingGuidelinesX { get; }

        private bool HasSnappingGuidelinesY { get; }

        public double[] SnappingGuidelinesY { get; }

        private bool HasRenderSize { get; }

        public double RenderWidth { get; }

        public double RenderHeight { get; }

        public bool HasSameReferenceDependencies(VisualStateSnapshot other)
        {
            return HasClipProperty == other.HasClipProperty &&
                ReferenceEquals(ClipReference, other.ClipReference) &&
                HasLayoutClipProperty == other.HasLayoutClipProperty &&
                LayoutClip.Equals(other.LayoutClip) &&
                HasTransformProperty == other.HasTransformProperty &&
                ReferenceEquals(TransformReference, other.TransformReference) &&
                HasOpacityMaskProperty == other.HasOpacityMaskProperty &&
                ReferenceEquals(OpacityMaskReference, other.OpacityMaskReference) &&
                HasEffectProperty == other.HasEffectProperty &&
                ReferenceEquals(EffectReference, other.EffectReference) &&
                HasBitmapEffectProperty == other.HasBitmapEffectProperty &&
                ReferenceEquals(BitmapEffectReference, other.BitmapEffectReference) &&
                HasBitmapEffectInputProperty == other.HasBitmapEffectInputProperty &&
                ReferenceEquals(BitmapEffectInputReference, other.BitmapEffectInputReference) &&
                HasCacheModeProperty == other.HasCacheModeProperty &&
                ReferenceEquals(CacheModeReference, other.CacheModeReference);
        }

        public bool Equals(VisualStateSnapshot other)
        {
            return HasOffset == other.HasOffset &&
                OffsetX.Equals(other.OffsetX) &&
                OffsetY.Equals(other.OffsetY) &&
                HasClipProperty == other.HasClipProperty &&
                ReferenceEquals(ClipReference, other.ClipReference) &&
                HasClipToBounds == other.HasClipToBounds &&
                ClipToBounds == other.ClipToBounds &&
                HasLayoutClipProperty == other.HasLayoutClipProperty &&
                LayoutClip.Equals(other.LayoutClip) &&
                HasTransformProperty == other.HasTransformProperty &&
                ReferenceEquals(TransformReference, other.TransformReference) &&
                HasScrollableAreaClipProperty == other.HasScrollableAreaClipProperty &&
                HasScrollableAreaClipRect == other.HasScrollableAreaClipRect &&
                ScrollClipX.Equals(other.ScrollClipX) &&
                ScrollClipY.Equals(other.ScrollClipY) &&
                ScrollClipWidth.Equals(other.ScrollClipWidth) &&
                ScrollClipHeight.Equals(other.ScrollClipHeight) &&
                Visibility == other.Visibility &&
                HasOpacity == other.HasOpacity &&
                Opacity.Equals(other.Opacity) &&
                HasOpacityMaskProperty == other.HasOpacityMaskProperty &&
                ReferenceEquals(OpacityMaskReference, other.OpacityMaskReference) &&
                HasEffectProperty == other.HasEffectProperty &&
                ReferenceEquals(EffectReference, other.EffectReference) &&
                HasBitmapEffectProperty == other.HasBitmapEffectProperty &&
                ReferenceEquals(BitmapEffectReference, other.BitmapEffectReference) &&
                HasBitmapEffectInputProperty == other.HasBitmapEffectInputProperty &&
                ReferenceEquals(BitmapEffectInputReference, other.BitmapEffectInputReference) &&
                HasCacheModeProperty == other.HasCacheModeProperty &&
                ReferenceEquals(CacheModeReference, other.CacheModeReference) &&
                HasBitmapScalingMode == other.HasBitmapScalingMode &&
                Equals(BitmapScalingMode, other.BitmapScalingMode) &&
                HasEdgeMode == other.HasEdgeMode &&
                Equals(EdgeMode, other.EdgeMode) &&
                HasClearTypeHint == other.HasClearTypeHint &&
                Equals(ClearTypeHint, other.ClearTypeHint) &&
                HasTextRenderingMode == other.HasTextRenderingMode &&
                Equals(TextRenderingMode, other.TextRenderingMode) &&
                HasTextHintingMode == other.HasTextHintingMode &&
                Equals(TextHintingMode, other.TextHintingMode) &&
                HasSnappingGuidelinesX == other.HasSnappingGuidelinesX &&
                DoubleArraysEqual(SnappingGuidelinesX, other.SnappingGuidelinesX) &&
                HasSnappingGuidelinesY == other.HasSnappingGuidelinesY &&
                DoubleArraysEqual(SnappingGuidelinesY, other.SnappingGuidelinesY) &&
                HasRenderSize == other.HasRenderSize &&
                RenderWidth.Equals(other.RenderWidth) &&
                RenderHeight.Equals(other.RenderHeight);
        }

        public override bool Equals(object? obj)
        {
            return obj is VisualStateSnapshot other && Equals(other);
        }

        public override int GetHashCode()
        {
            var hash = new HashCode();
            hash.Add(HasOffset);
            hash.Add(OffsetX);
            hash.Add(OffsetY);
            hash.Add(HasClipProperty);
            hash.Add(GetReferenceHashCode(ClipReference));
            hash.Add(HasClipToBounds);
            hash.Add(ClipToBounds);
            hash.Add(HasLayoutClipProperty);
            hash.Add(LayoutClip);
            hash.Add(HasTransformProperty);
            hash.Add(GetReferenceHashCode(TransformReference));
            hash.Add(HasScrollableAreaClipProperty);
            hash.Add(HasScrollableAreaClipRect);
            hash.Add(ScrollClipX);
            hash.Add(ScrollClipY);
            hash.Add(ScrollClipWidth);
            hash.Add(ScrollClipHeight);
            hash.Add(HasOpacity);
            hash.Add(Visibility);
            hash.Add(Opacity);
            hash.Add(HasOpacityMaskProperty);
            hash.Add(GetReferenceHashCode(OpacityMaskReference));
            hash.Add(HasEffectProperty);
            hash.Add(GetReferenceHashCode(EffectReference));
            hash.Add(HasBitmapEffectProperty);
            hash.Add(GetReferenceHashCode(BitmapEffectReference));
            hash.Add(HasBitmapEffectInputProperty);
            hash.Add(GetReferenceHashCode(BitmapEffectInputReference));
            hash.Add(HasCacheModeProperty);
            hash.Add(GetReferenceHashCode(CacheModeReference));
            hash.Add(HasBitmapScalingMode);
            hash.Add(BitmapScalingMode);
            hash.Add(HasEdgeMode);
            hash.Add(EdgeMode);
            hash.Add(HasClearTypeHint);
            hash.Add(ClearTypeHint);
            hash.Add(HasTextRenderingMode);
            hash.Add(TextRenderingMode);
            hash.Add(HasTextHintingMode);
            hash.Add(TextHintingMode);
            hash.Add(HasSnappingGuidelinesX);
            AddDoubleArrayHash(ref hash, SnappingGuidelinesX);
            hash.Add(HasSnappingGuidelinesY);
            AddDoubleArrayHash(ref hash, SnappingGuidelinesY);
            hash.Add(HasRenderSize);
            hash.Add(RenderWidth);
            hash.Add(RenderHeight);
            return hash.ToHashCode();
        }

        private static bool DoubleArraysEqual(double[] left, double[] right)
        {
            if (ReferenceEquals(left, right))
            {
                return true;
            }

            if (left.Length != right.Length)
            {
                return false;
            }

            for (var i = 0; i < left.Length; i++)
            {
                if (!left[i].Equals(right[i]))
                {
                    return false;
                }
            }

            return true;
        }

        private static void AddDoubleArrayHash(ref HashCode hash, double[] values)
        {
            hash.Add(values.Length);
            for (var i = 0; i < values.Length; i++)
            {
                hash.Add(values[i]);
            }
        }

        private static int GetReferenceHashCode(object? value)
        {
            return value == null ? 0 : RuntimeHelpers.GetHashCode(value);
        }
    }

    private struct VisualStateSnapshotBuilder
    {
        private global::ProGPU.Wpf.Interop.PortableVisualVisibility? _visibility;
        private bool _hasOffset;
        private double _offsetX;
        private double _offsetY;
        private bool _hasClipProperty;
        private object? _clipReference;
        private bool _hasClipToBounds;
        private bool _clipToBounds;
        private bool _hasLayoutClipProperty;
        private WpfLayoutClipKey _layoutClip;
        private bool _hasTransformProperty;
        private object? _transformReference;
        private bool _hasScrollableAreaClipProperty;
        private bool _hasScrollableAreaClipRect;
        private double _scrollClipX;
        private double _scrollClipY;
        private double _scrollClipWidth;
        private double _scrollClipHeight;
        private bool _hasOpacity;
        private double _opacity;
        private bool _hasOpacityMaskProperty;
        private object? _opacityMaskReference;
        private bool _hasEffectProperty;
        private object? _effectReference;
        private bool _hasBitmapEffectProperty;
        private object? _bitmapEffectReference;
        private bool _hasBitmapEffectInputProperty;
        private object? _bitmapEffectInputReference;
        private bool _hasCacheModeProperty;
        private object? _cacheModeReference;
        private bool _hasBitmapScalingMode;
        private object? _bitmapScalingMode;
        private bool _hasEdgeMode;
        private object? _edgeMode;
        private bool _hasClearTypeHint;
        private object? _clearTypeHint;
        private bool _hasTextRenderingMode;
        private object? _textRenderingMode;
        private bool _hasTextHintingMode;
        private object? _textHintingMode;
        private bool _hasSnappingGuidelinesX;
        private double[]? _snappingGuidelinesX;
        private bool _hasSnappingGuidelinesY;
        private double[]? _snappingGuidelinesY;
        private bool _hasRenderSize;
        private double _renderWidth;
        private double _renderHeight;

        public bool HasState { get; private set; }

        public void SetVisibility(global::ProGPU.Wpf.Interop.PortableVisualVisibility visibility)
        {
            HasState = true;
            _visibility = visibility;
        }

        public void SetOffset(double x, double y)
        {
            HasState = true;
            _hasOffset = true;
            _offsetX = x;
            _offsetY = y;
        }

        public void SetClip(object? clip)
        {
            HasState = true;
            _hasClipProperty = true;
            _clipReference = clip;
        }

        public void SetClipToBounds(bool clipToBounds)
        {
            HasState = true;
            _hasClipToBounds = true;
            _clipToBounds = clipToBounds;
        }

        public void SetLayoutClip(object? clip, WpfLayoutClipKey previous)
        {
            HasState = true;
            _hasLayoutClipProperty = true;
            _layoutClip = WpfLayoutClipKey.Capture(clip, previous);
        }

        public void SetCapturedLayoutClip(WpfLayoutClipKey captured)
        {
            HasState = true;
            _hasLayoutClipProperty = true;
            _layoutClip = captured;
        }

        public void SetTransform(object? transform)
        {
            HasState = true;
            _hasTransformProperty = true;
            _transformReference = transform;
        }

        public void SetScrollableAreaClip(double x, double y, double width, double height)
        {
            HasState = true;
            _hasScrollableAreaClipProperty = true;
            _hasScrollableAreaClipRect = true;
            _scrollClipX = x;
            _scrollClipY = y;
            _scrollClipWidth = width;
            _scrollClipHeight = height;
        }

        public void SetOpacity(double opacity)
        {
            HasState = true;
            _hasOpacity = true;
            _opacity = opacity;
        }

        public void SetOpacityMask(object? opacityMask)
        {
            HasState = true;
            _hasOpacityMaskProperty = true;
            _opacityMaskReference = opacityMask;
        }

        public void SetEffect(object? effect)
        {
            HasState = true;
            _hasEffectProperty = true;
            _effectReference = effect;
        }

        public void SetBitmapEffect(object? bitmapEffect)
        {
            HasState = true;
            _hasBitmapEffectProperty = true;
            _bitmapEffectReference = bitmapEffect;
        }

        public void SetBitmapEffectInput(object? bitmapEffectInput)
        {
            HasState = true;
            _hasBitmapEffectInputProperty = true;
            _bitmapEffectInputReference = bitmapEffectInput;
        }

        public void SetCacheMode(object? cacheMode)
        {
            HasState = true;
            _hasCacheModeProperty = true;
            _cacheModeReference = cacheMode;
        }

        public void SetBitmapScalingMode(object? bitmapScalingMode)
        {
            HasState = true;
            _hasBitmapScalingMode = true;
            _bitmapScalingMode = bitmapScalingMode;
        }

        public void SetEdgeMode(object? edgeMode)
        {
            HasState = true;
            _hasEdgeMode = true;
            _edgeMode = edgeMode;
        }

        public void SetClearTypeHint(object? clearTypeHint)
        {
            HasState = true;
            _hasClearTypeHint = true;
            _clearTypeHint = clearTypeHint;
        }

        public void SetTextRenderingMode(object? textRenderingMode)
        {
            HasState = true;
            _hasTextRenderingMode = true;
            _textRenderingMode = textRenderingMode;
        }

        public void SetTextHintingMode(object? textHintingMode)
        {
            HasState = true;
            _hasTextHintingMode = true;
            _textHintingMode = textHintingMode;
        }

        public void SetSnappingGuidelinesX(double[]? guidelines)
        {
            HasState = true;
            _hasSnappingGuidelinesX = true;
            _snappingGuidelinesX = guidelines ?? Array.Empty<double>();
        }

        public void SetSnappingGuidelinesY(double[]? guidelines)
        {
            HasState = true;
            _hasSnappingGuidelinesY = true;
            _snappingGuidelinesY = guidelines ?? Array.Empty<double>();
        }

        public void SetRenderSize(double width, double height)
        {
            HasState = true;
            _hasRenderSize = true;
            _renderWidth = width;
            _renderHeight = height;
        }

        public readonly VisualStateSnapshot ToSnapshot()
        {
            return new VisualStateSnapshot(
                _hasOffset,
                _offsetX,
                _offsetY,
                _hasClipProperty,
                _clipReference,
                _hasClipToBounds,
                _clipToBounds,
                _hasLayoutClipProperty,
                _layoutClip,
                _hasTransformProperty,
                _transformReference,
                _hasScrollableAreaClipProperty,
                _hasScrollableAreaClipRect,
                _scrollClipX,
                _scrollClipY,
                _scrollClipWidth,
                _scrollClipHeight,
                _hasOpacity,
                _opacity,
                _hasOpacityMaskProperty,
                _opacityMaskReference,
                _hasEffectProperty,
                _effectReference,
                _hasBitmapEffectProperty,
                _bitmapEffectReference,
                _hasBitmapEffectInputProperty,
                _bitmapEffectInputReference,
                _hasCacheModeProperty,
                _cacheModeReference,
                _hasBitmapScalingMode,
                _bitmapScalingMode,
                _hasEdgeMode,
                _edgeMode,
                _hasClearTypeHint,
                _clearTypeHint,
                _hasTextRenderingMode,
                _textRenderingMode,
                _hasTextHintingMode,
                _textHintingMode,
                _hasSnappingGuidelinesX,
                _snappingGuidelinesX,
                _hasSnappingGuidelinesY,
                _snappingGuidelinesY,
                _hasRenderSize,
                _renderWidth,
                _renderHeight,
                _visibility);
        }
    }

    private void ClearSubscriptions()
    {
        foreach (SourceSubscriptionEntry entry in _subscriptionsBySource.Values)
        {
            entry.DisposeAll();
        }

        _subscriptionsBySource.Clear();
        _subscriptionCount = 0;
    }

    private void RemoveStaleSubscriptions(HashSet<object> visited)
    {
        if (_subscriptionsBySource.Count == 0)
        {
            return;
        }

        object[]? staleSources = null;
        var staleSourceCount = 0;
        try
        {
            foreach (var entry in _subscriptionsBySource)
            {
                if (!visited.Contains(entry.Key))
                {
                    WpfPooledRemovalBuffer.Add(
                        ref staleSources,
                        ref staleSourceCount,
                        _subscriptionsBySource.Count,
                        entry.Key);
                }
            }

            for (var i = 0; i < staleSourceCount; i++)
            {
                object key = staleSources![i];
                if (_subscriptionsBySource.Remove(key, out SourceSubscriptionEntry? entry))
                {
                    _subscriptionCount = Math.Max(0, _subscriptionCount - entry.Count);
                    entry.DisposeAll();
                }
            }
        }
        finally
        {
            WpfPooledRemovalBuffer.Return(staleSources, staleSourceCount);
        }
    }

    private static void RemoveStaleVisualStateSnapshots(
        Dictionary<object, VisualStateSnapshot> snapshots,
        HashSet<object> visited)
    {
        if (snapshots.Count == 0)
        {
            return;
        }

        object[]? staleSources = null;
        var staleSourceCount = 0;
        try
        {
            foreach (var entry in snapshots)
            {
                if (!visited.Contains(entry.Key))
                {
                    WpfPooledRemovalBuffer.Add(
                        ref staleSources,
                        ref staleSourceCount,
                        snapshots.Count,
                        entry.Key);
                }
            }

            for (var i = 0; i < staleSourceCount; i++)
            {
                snapshots.Remove(staleSources![i]);
            }
        }
        finally
        {
            WpfPooledRemovalBuffer.Return(staleSources, staleSourceCount);
        }
    }

    private readonly struct InvalidationSubscription
    {
        private readonly IDisposable? _disposable;
        private readonly INotifyPropertyChanged? _propertyChanged;
        private readonly PropertyChangedEventHandler? _propertyChangedHandler;
        private readonly INotifyCollectionChanged? _collectionChanged;
        private readonly NotifyCollectionChangedEventHandler? _collectionChangedHandler;

        private InvalidationSubscription(
            IDisposable? disposable,
            INotifyPropertyChanged? propertyChanged,
            PropertyChangedEventHandler? propertyChangedHandler,
            INotifyCollectionChanged? collectionChanged,
            NotifyCollectionChangedEventHandler? collectionChangedHandler)
        {
            _disposable = disposable;
            _propertyChanged = propertyChanged;
            _propertyChangedHandler = propertyChangedHandler;
            _collectionChanged = collectionChanged;
            _collectionChangedHandler = collectionChangedHandler;
        }

        public static InvalidationSubscription ForDisposable(IDisposable disposable)
        {
            ArgumentNullException.ThrowIfNull(disposable);
            return new InvalidationSubscription(disposable, null, null, null, null);
        }

        public static InvalidationSubscription ForPropertyChanged(
            INotifyPropertyChanged source,
            PropertyChangedEventHandler handler)
        {
            ArgumentNullException.ThrowIfNull(source);
            ArgumentNullException.ThrowIfNull(handler);
            return new InvalidationSubscription(null, source, handler, null, null);
        }

        public static InvalidationSubscription ForCollectionChanged(
            INotifyCollectionChanged source,
            NotifyCollectionChangedEventHandler handler)
        {
            ArgumentNullException.ThrowIfNull(source);
            ArgumentNullException.ThrowIfNull(handler);
            return new InvalidationSubscription(null, null, null, source, handler);
        }

        public void Dispose()
        {
            if (_disposable != null)
            {
                TryDisposeInvalidationSubscription(_disposable);
                return;
            }

            if (_propertyChanged != null && _propertyChangedHandler != null)
            {
                TryUnsubscribePropertyChanged(_propertyChanged, _propertyChangedHandler);
                return;
            }

            if (_collectionChanged != null && _collectionChangedHandler != null)
            {
                TryUnsubscribeCollectionChanged(_collectionChanged, _collectionChangedHandler);
            }
        }
    }

    private sealed class SourceInvalidationHandler
    {
        private readonly WpfVisualInvalidationTracker _tracker;
        private readonly object _source;

        public SourceInvalidationHandler(WpfVisualInvalidationTracker tracker, object source)
        {
            _tracker = tracker;
            _source = source;
        }

        public void OnInvalidated(object? sender, EventArgs e)
        {
            _tracker.MarkDirtyAndRefresh(_source);
        }
    }

    private sealed class ProGpuTextureInvalidationSubscription : IDisposable
    {
        private IProGpuInvalidatingTextureSource? _source;
        private EventHandler? _handler;

        public ProGpuTextureInvalidationSubscription(
            IProGpuInvalidatingTextureSource source,
            EventHandler handler)
        {
            _source = source;
            _handler = handler;
        }

        public void Dispose()
        {
            var source = Interlocked.Exchange(ref _source, null);
            var handler = Interlocked.Exchange(ref _handler, null);
            if (source != null && handler != null)
            {
                source.TextureChanged -= handler;
            }
        }
    }

    private sealed class PropertyChangedInvalidationHandler
    {
        private readonly WpfVisualInvalidationTracker _tracker;
        private readonly object _source;

        public PropertyChangedInvalidationHandler(WpfVisualInvalidationTracker tracker, object source)
        {
            _tracker = tracker;
            _source = source;
        }

        public void OnPropertyChanged(object? sender, PropertyChangedEventArgs e)
        {
            _tracker.MarkDirtyAndRefresh(_source);
        }
    }

    private sealed class CollectionChangedInvalidationHandler
    {
        private readonly WpfVisualInvalidationTracker _tracker;
        private readonly object _source;

        public CollectionChangedInvalidationHandler(WpfVisualInvalidationTracker tracker, object source)
        {
            _tracker = tracker;
            _source = source;
        }

        public void OnCollectionChanged(object? sender, NotifyCollectionChangedEventArgs e)
        {
            _tracker.MarkDirtyAndRefresh(_source);
        }
    }
}
