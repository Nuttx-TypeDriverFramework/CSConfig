using System.Reflection;

namespace CSConfig.Hardware;

/// <summary>
/// Per-board immutable device graph flattener, topological binder, and post-compile reference remapper.
/// </summary>
public static class PlatformGraphBinder
{
    public static IReadOnlyList<IDeviceNode>? Bind(
        IEnumerable<IDeviceNode>? roots,
        IChip chip,
        IClockPlan? clock,
        string fallbackSourceFile,
        string? sourceRootDir,
        ValidationContext ctx) =>
        Bind(roots, chip, clock, fallbackSourceFile, sourceRootDir, ctx, out _, preboundRemap: null);

    public static IReadOnlyList<IDeviceNode>? Bind(
        IEnumerable<IDeviceNode>? roots,
        IChip chip,
        IClockPlan? clock,
        string fallbackSourceFile,
        string? sourceRootDir,
        ValidationContext ctx,
        out IReadOnlyDictionary<IDeviceNode, IDeviceNode> remapOut,
        IReadOnlyDictionary<IDeviceNode, IDeviceNode>? preboundRemap = null)
    {
        ArgumentNullException.ThrowIfNull(chip);
        ArgumentNullException.ThrowIfNull(ctx);

        remapOut = new Dictionary<IDeviceNode, IDeviceNode>(ReferenceEqualityComparer.Instance);
        string effectiveFile = string.IsNullOrWhiteSpace(fallbackSourceFile) ? "board.cs" : fallbackSourceFile;
        SourceRef devicesSrc = new SourceRef(effectiveFile, nameof(BoardDefinition.Devices)).Normalize(sourceRootDir);

        if (roots is null)
        {
            ctx.Error(devicesSrc, "OSCFG_TOPOLOGY", "BoardDefinition.Devices must not be null.");
            return null;
        }

        int errorsBefore = ctx.Errors.Count;

        // Pass 1: deterministic pre-order DFS flatten + structural duplicate/cycle guards.
        var orderedOrig = new List<IDeviceNode>();
        var visited = new HashSet<IDeviceNode>(ReferenceEqualityComparer.Instance);
        var inStack = new HashSet<IDeviceNode>(ReferenceEqualityComparer.Instance);
        var assignedParent = new Dictionary<IDeviceNode, IDeviceNode>(ReferenceEqualityComparer.Instance);
        var isTopLevel = new HashSet<IDeviceNode>(ReferenceEqualityComparer.Instance);

        SourceRef SafeNodeSource(IDeviceNode node)
        {
            try
            {
                return node.Source is { } src
                    ? src.Normalize(sourceRootDir)
                    : devicesSrc;
            }
            catch
            {
                return devicesSrc;
            }
        }

        static string SafeNodeLabel(IDeviceNode node)
        {
            try
            {
                return string.IsNullOrWhiteSpace(node.Name) ? "<unnamed>" : node.Name;
            }
            catch
            {
                return "<unnamed>";
            }
        }

        void Visit(IDeviceNode? node, IDeviceNode? enclosingParent)
        {
            if (node is null)
            {
                SourceRef errSrc = enclosingParent is null ? devicesSrc : SafeNodeSource(enclosingParent);
                string desc = enclosingParent is null
                    ? "Board Devices must not contain null entries."
                    : $"Device '{SafeNodeLabel(enclosingParent)}' ChildDevices must not contain null entries.";
                ctx.Error(errSrc, "OSCFG_TOPOLOGY", desc);
                return;
            }

            if (inStack.Contains(node))
            {
                ctx.Error(SafeNodeSource(node), "OSCFG_TOPOLOGY",
                    $"Cyclic nested child device declaration involving '{SafeNodeLabel(node)}'.");
                return;
            }

            if (!visited.Add(node))
            {
                string label = SafeNodeLabel(node);
                SourceRef errSrc = SafeNodeSource(node);
                if (enclosingParent is null && assignedParent.TryGetValue(node, out var existingParent))
                {
                    ctx.Error(errSrc, "OSCFG_TOPOLOGY",
                        $"Device '{label}' is already nested inside '{SafeNodeLabel(existingParent)}'; omit the redundant top-level entry.");
                }
                else if (enclosingParent is not null && isTopLevel.Contains(node))
                {
                    ctx.Error(errSrc, "OSCFG_TOPOLOGY",
                        $"Device '{label}' is declared both at top level and nested inside '{SafeNodeLabel(enclosingParent)}'; omit the redundant top-level entry.");
                }
                else if (enclosingParent is not null && assignedParent.TryGetValue(node, out var firstParent))
                {
                    ctx.Error(errSrc, "OSCFG_TOPOLOGY",
                        $"Device '{label}' is nested inside multiple parents ('{SafeNodeLabel(firstParent)}' and '{SafeNodeLabel(enclosingParent)}').");
                }
                else
                {
                    ctx.Error(errSrc, "OSCFG_TOPOLOGY",
                        $"Duplicate device instance '{label}' detected in board Devices.");
                }
                return;
            }

            if (enclosingParent is null)
            {
                isTopLevel.Add(node);
            }
            else
            {
                IDeviceNode? explicitParent = null;
                try
                {
                    explicitParent = node.Parent;
                }
                catch
                {
                    // Handled during metadata/pass-2 evaluation.
                }

                if (explicitParent is not null && !ReferenceEquals(explicitParent, enclosingParent))
                {
                    ctx.Error(SafeNodeSource(node), "OSCFG_TOPOLOGY",
                        $"Device '{SafeNodeLabel(node)}' declares explicit Parent '{SafeNodeLabel(explicitParent)}' conflicting with enclosing parent '{SafeNodeLabel(enclosingParent)}'.");
                }
                assignedParent[node] = enclosingParent;
            }

            orderedOrig.Add(node);

            if (node is IHasChildDevices container)
            {
                inStack.Add(node);
                try
                {
                    IEnumerable<IDeviceNode>? children = container.ChildDevices;
                    if (children is null)
                    {
                        ctx.Error(SafeNodeSource(node), "OSCFG_TOPOLOGY",
                            $"Device '{SafeNodeLabel(node)}' ChildDevices must not be null.");
                    }
                    else
                    {
                        foreach (var child in children)
                            Visit(child, node);
                    }
                }
                catch (Exception ex) when (ex is InvalidDataException or KeyNotFoundException or ArgumentException or TargetInvocationException or TypeInitializationException)
                {
                    ctx.Error(SafeNodeSource(node), "OSCFG_TOPOLOGY", UnwrapMessage(ex));
                }
                finally
                {
                    inStack.Remove(node);
                }
            }
        }

        try
        {
            foreach (var root in roots)
                Visit(root, enclosingParent: null);
        }
        catch (Exception ex) when (ex is InvalidDataException or KeyNotFoundException or ArgumentException or TargetInvocationException or TypeInitializationException)
        {
            ctx.Error(devicesSrc, "OSCFG_TOPOLOGY", UnwrapMessage(ex));
            return null;
        }

        // Pass 1.5: validate device identity & family/driver metadata before binding (clock-independent).
        foreach (var dev in orderedOrig)
        {
            SourceRef devErrSrc = devicesSrc;
            try
            {
                if (dev.Source is null)
                {
                    ctx.Error(devicesSrc, "OSCFG_TOPOLOGY",
                        $"Device '{dev.Name ?? "<null>"}' Source must not be null.");
                }
                else
                {
                    devErrSrc = dev.Source.Normalize(sourceRootDir);
                }

                string? devName = dev.Name;
                if (devName is null)
                    ctx.Error(devErrSrc, "OSCFG_TOPOLOGY", "Device Name must not be null.");

                string label = string.IsNullOrWhiteSpace(devName) ? "<unnamed>" : devName;
                if (dev.Driver is null)
                {
                    ctx.Error(devErrSrc, "OSCFG_TOPOLOGY", $"Device '{label}' Driver must not be null.");
                }
                else
                {
                    if (dev.Driver.Family is null)
                        ctx.Error(devErrSrc, "OSCFG_TOPOLOGY", $"Device '{label}' Driver.Family must not be null.");
                    if (dev.Driver.ConfigType is null)
                        ctx.Error(devErrSrc, "OSCFG_CONFIG_MISSING", $"Device '{label}' Driver.ConfigType must not be null.");
                }

                if (dev.Family is null)
                {
                    ctx.Error(devErrSrc, "OSCFG_TOPOLOGY", $"Device '{label}' Family must not be null.");
                }
                else if (dev.Family.FamilyConfigType is null)
                {
                    ctx.Error(devErrSrc, "OSCFG_CONFIG_MISSING", $"Device '{label}' Family.FamilyConfigType must not be null.");
                }
            }
            catch (Exception ex) when (ex is InvalidDataException or KeyNotFoundException or ArgumentException or TargetInvocationException or TypeInitializationException)
            {
                ctx.Error(devErrSrc, "OSCFG_TOPOLOGY", UnwrapMessage(ex));
            }
        }

        if (ctx.Errors.Count > errorsBefore)
            return null;

        int count = orderedOrig.Count;
        if (count == 0)
            return Array.Empty<IDeviceNode>();

        // Pass 2: Kahn topological bind over {AssignedParent} U DeclaredReferences.
        var indexByOrig = new Dictionary<IDeviceNode, int>(count, ReferenceEqualityComparer.Instance);
        for (int i = 0; i < count; i++)
            indexByOrig[orderedOrig[i]] = i;

        var dependents = new List<int>[count];
        var inDegree = new int[count];
        for (int i = 0; i < count; i++)
            dependents[i] = [];

        int prereqErrorsBefore = ctx.Errors.Count;
        var addedPrereqs = new HashSet<int>();
        for (int i = 0; i < count; i++)
        {
            addedPrereqs.Clear();
            var node = orderedOrig[i];

            void AddPrereq(IDeviceNode? dep)
            {
                if (dep is null)
                    return;
                if (indexByOrig.TryGetValue(dep, out int depIdx) && addedPrereqs.Add(depIdx))
                {
                    dependents[depIdx].Add(i);
                    inDegree[i]++;
                }
            }

            try
            {
                IDeviceNode? effectiveParent = assignedParent.TryGetValue(node, out var ap) ? ap : node.Parent;
                AddPrereq(effectiveParent);

                if (node is IBindableDeviceNode bindable)
                {
                    IEnumerable<IDeviceNode>? declaredRefs = bindable.DeclaredReferences;
                    if (declaredRefs is not null)
                    {
                        foreach (var dep in declaredRefs)
                            AddPrereq(dep);
                    }
                }
            }
            catch (Exception ex) when (ex is InvalidDataException or KeyNotFoundException or ArgumentException or TargetInvocationException or TypeInitializationException)
            {
                HardwareDiagnostics.NormalizeDiagnosticException(ex, SafeNodeSource(node), sourceRootDir, ctx);
            }
        }

        if (ctx.Errors.Count > prereqErrorsBefore)
            return null;

        var ready = new PriorityQueue<int, int>();
        for (int i = 0; i < count; i++)
        {
            if (inDegree[i] == 0)
                ready.Enqueue(i, i);
        }

        var remap = new Dictionary<IDeviceNode, IDeviceNode>(
            count + (preboundRemap?.Count ?? 0),
            ReferenceEqualityComparer.Instance);
        if (preboundRemap is not null)
        {
            foreach (var (preOrig, preBound) in preboundRemap)
                remap[preOrig] = preBound;
        }
        int processed = 0;
        while (ready.Count > 0)
        {
            int idx = ready.Dequeue();
            processed++;
            var orig = orderedOrig[idx];

            if (orig is IBindableDeviceNode bindable)
            {
                IDeviceNode? resolvedAssignedParent = null;
                if (assignedParent.TryGetValue(orig, out var rawAssigned))
                    resolvedAssignedParent = remap.TryGetValue(rawAssigned, out var boundAssigned) ? boundAssigned : rawAssigned;

                var nodeCtx = new NodeBindContext(chip, clock, resolvedAssignedParent, remap, ctx, isRemapOnly: false);
                try
                {
                    IDeviceNode bound = bindable.Bind(nodeCtx);
                    if (bound is null)
                    {
                        ctx.Error(SafeNodeSource(orig), "OSCFG_TOPOLOGY",
                            $"Bind() on device '{SafeNodeLabel(orig)}' returned null.");
                        remap[orig] = orig;
                    }
                    else if (ReferenceEquals(bound, bindable))
                    {
                        ctx.Error(SafeNodeSource(orig), "OSCFG_TOPOLOGY",
                            $"Bind() on device '{SafeNodeLabel(orig)}' must return a new immutable instance.");
                        remap[orig] = bound;
                    }
                    else
                    {
                        remap[orig] = bound;
                    }
                }
                catch (Exception ex) when (ex is InvalidDataException or KeyNotFoundException or ArgumentException or TargetInvocationException or TypeInitializationException)
                {
                    HardwareDiagnostics.NormalizeDiagnosticException(ex, SafeNodeSource(orig), sourceRootDir, ctx);
                    remap[orig] = orig;
                }
            }
            else
            {
                remap[orig] = orig;
            }

            foreach (int depConsumer in dependents[idx])
            {
                if (--inDegree[depConsumer] == 0)
                    ready.Enqueue(depConsumer, depConsumer);
            }
        }

        if (processed < count)
        {
            var remaining = new List<int>(count - processed);
            bool hasBindableInCycle = false;
            for (int i = 0; i < count; i++)
            {
                if (inDegree[i] > 0)
                {
                    remaining.Add(i);
                    if (orderedOrig[i] is IBindableDeviceNode)
                        hasBindableInCycle = true;
                }
            }

            if (!hasBindableInCycle)
            {
                // Branch (a): pure non-bindable cycle -> pass through untouched to OrderDevices.
                foreach (int idx in remaining)
                    remap[orderedOrig[idx]] = orderedOrig[idx];
            }
            else
            {
                // Branch (b): cycle involves at least one IBindableDeviceNode -> emit canonical diagnostic and halt.
                SourceRef cycleSrc = SafeNodeSource(orderedOrig[remaining[0]]);
                var sortedNames = remaining
                    .Select(idx => orderedOrig[idx].Name)
                    .OrderBy(static name => name, StringComparer.Ordinal);
                ctx.Error(cycleSrc, "OSCFG_TOPOLOGY",
                    $"Cyclic device dependency detected involving: {string.Join(", ", sortedNames)}.");
                return null;
            }
        }

        if (ctx.Errors.Count > errorsBefore)
            return null;

        // Return in Pass 1 DFS pre-order (preserves IMemoryWindowContributor declaration order).
        var result = new IDeviceNode[count];
        for (int i = 0; i < count; i++)
            result[i] = remap[orderedOrig[i]];
        remapOut = remap;
        return result;
    }

    public static IReadOnlyList<IDeviceNode> RemapOnly(
        IReadOnlyList<IDeviceNode> devices,
        IReadOnlyDictionary<IDeviceNode, IDeviceNode> replacements,
        IChip chip,
        IClockPlan? clock,
        ValidationContext ctx) =>
        RemapOnly(devices, replacements, chip, clock, ctx, out _);

    public static IReadOnlyList<IDeviceNode> RemapOnly(
        IReadOnlyList<IDeviceNode> devices,
        IReadOnlyDictionary<IDeviceNode, IDeviceNode> replacements,
        IChip chip,
        IClockPlan? clock,
        ValidationContext ctx,
        out IReadOnlyDictionary<IDeviceNode, IDeviceNode> appliedRemap)
    {
        ArgumentNullException.ThrowIfNull(devices);
        ArgumentNullException.ThrowIfNull(replacements);
        ArgumentNullException.ThrowIfNull(chip);
        ArgumentNullException.ThrowIfNull(ctx);

        var initialRemap = new Dictionary<IDeviceNode, IDeviceNode>(replacements, ReferenceEqualityComparer.Instance);
        int count = devices.Count;
        if (count == 0 || replacements.Count == 0)
        {
            appliedRemap = initialRemap;
            return devices;
        }

        var indexByNode = new Dictionary<IDeviceNode, int>(count, ReferenceEqualityComparer.Instance);
        for (int i = 0; i < count; i++)
            indexByNode.TryAdd(devices[i], i);

        var dependents = new List<int>[count];
        var prereqs = new List<int>[count];
        for (int i = 0; i < count; i++)
        {
            dependents[i] = [];
            prereqs[i] = [];
        }

        var affected = new HashSet<int>();
        var queue = new Queue<int>();
        var seenPrereqs = new HashSet<int>();

        static SourceRef SafeRemapSource(IDeviceNode node)
        {
            try
            {
                if (node.Source is { } src)
                    return src;
            }
            catch
            {
            }

            try
            {
                string label = string.IsNullOrWhiteSpace(node.Name) ? nameof(BoardDefinition.Devices) : node.Name;
                return new SourceRef("board.cs", label);
            }
            catch
            {
                return new SourceRef("board.cs", nameof(BoardDefinition.Devices));
            }
        }

        for (int i = 0; i < count; i++)
        {
            var node = devices[i];
            if (node is not IBindableDeviceNode bindable)
                continue;

            seenPrereqs.Clear();
            bool directlyAffected = false;

            void InspectDep(IDeviceNode? dep)
            {
                if (dep is null)
                    return;
                if (replacements.ContainsKey(dep))
                    directlyAffected = true;
                if (indexByNode.TryGetValue(dep, out int depIdx) && seenPrereqs.Add(depIdx))
                {
                    dependents[depIdx].Add(i);
                    prereqs[i].Add(depIdx);
                }
            }

            try
            {
                InspectDep(node.Parent);
                IEnumerable<IDeviceNode>? declaredRefs = bindable.DeclaredReferences;
                if (declaredRefs is not null)
                {
                    foreach (var dep in declaredRefs)
                        InspectDep(dep);
                }
            }
            catch (Exception ex) when (ex is InvalidDataException or KeyNotFoundException or ArgumentException or TargetInvocationException or TypeInitializationException)
            {
                HardwareDiagnostics.NormalizeDiagnosticException(ex, SafeRemapSource(node), sourceRootDirectory: null, ctx);
                continue;
            }

            if (directlyAffected && affected.Add(i))
                queue.Enqueue(i);
        }

        // Transitively expand affected closure across IBindableDeviceNode dependents.
        while (queue.Count > 0)
        {
            int cur = queue.Dequeue();
            foreach (int depConsumer in dependents[cur])
            {
                if (devices[depConsumer] is IBindableDeviceNode && affected.Add(depConsumer))
                    queue.Enqueue(depConsumer);
            }
        }

        // Zero-overhead fast path when no node references any replaced instance.
        if (affected.Count == 0)
        {
            appliedRemap = initialRemap;
            return devices;
        }

        var inDegree = new Dictionary<int, int>(affected.Count);
        var ready = new PriorityQueue<int, int>();
        foreach (int idx in affected)
        {
            int deg = 0;
            foreach (int p in prereqs[idx])
            {
                if (affected.Contains(p))
                    deg++;
            }
            inDegree[idx] = deg;
            if (deg == 0)
                ready.Enqueue(idx, idx);
        }

        var remap = initialRemap;
        while (ready.Count > 0)
        {
            int idx = ready.Dequeue();
            var orig = devices[idx];
            if (orig is IBindableDeviceNode bindable)
            {
                var nodeCtx = new NodeBindContext(chip, clock, assignedParent: null, remap, ctx, isRemapOnly: true);
                try
                {
                    IDeviceNode updated = bindable.Bind(nodeCtx);
                    if (updated is not null)
                        remap[orig] = updated;
                }
                catch (Exception ex) when (ex is InvalidDataException or KeyNotFoundException or ArgumentException or TargetInvocationException or TypeInitializationException)
                {
                    HardwareDiagnostics.NormalizeDiagnosticException(ex, SafeRemapSource(orig), sourceRootDirectory: null, ctx);
                    remap[orig] = orig;
                }
            }

            foreach (int depConsumer in dependents[idx])
            {
                if (!inDegree.TryGetValue(depConsumer, out int deg))
                    continue;
                int next = deg - 1;
                inDegree[depConsumer] = next;
                if (next == 0)
                    ready.Enqueue(depConsumer, depConsumer);
            }
        }

        var result = new IDeviceNode[count];
        for (int i = 0; i < count; i++)
            result[i] = affected.Contains(i) && remap.TryGetValue(devices[i], out var updated) ? updated : devices[i];
        appliedRemap = remap;
        return result;
    }

    private static string UnwrapMessage(Exception ex)
    {
        Exception cur = ex;
        while (cur is TargetInvocationException or TypeInitializationException && cur.InnerException is not null)
            cur = cur.InnerException;
        return string.IsNullOrWhiteSpace(cur.Message) ? cur.GetType().Name : cur.Message;
    }
}
