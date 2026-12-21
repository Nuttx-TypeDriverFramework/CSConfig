#:project ../CSConfig.Config.csproj
using CSConfig.Runtime;

// 1. Positive Case 1: Bidirectional convergent .Changed linkage (A + B == 100) settles in 1 step.
{
    Config<int> partA = null!;
    Config<int> partB = null!;
    var model = ConvertedConfig.FromModule(new("convergent/CSConfig.cs", m =>
    {
        partA = m.Config("PART_A", "Part A", 40);
        partB = m.Config("PART_B", "Part B", 60);
        partA.Changed += (_, _) => partB.Value = 100 - partA.Value;
        partB.Changed += (_, _) => partA.Value = 100 - partB.Value;
    }));

    Check(partA.Value == 40 && partB.Value == 60, "Initial convergent defaults");

    partA.Value = 25;
    Check(partA.Value == 25 && partB.Value == 75, "Bidirectional A->B settles at 25 + 75 = 100");

    partB.Value = 90;
    Check(partB.Value == 90 && partA.Value == 10, "Bidirectional B->A settles at 10 + 90 = 100");

    model.SetValues(new Dictionary<string, string> { ["PART_A"] = "0" });
    Check(partA.Value == 0 && partB.Value == 100, "Boundary 0 + 100 = 100 settles cleanly");
}

// 2. Positive Case 2: Monotone mutual AuthorBranches.Run settles cleanly.
{
    Config<bool> a = null!;
    Config<bool> b = null!;
    _ = ConvertedConfig.FromModule(new("monotone/CSConfig.cs", m =>
    {
        a = m.Config("MONO_A", "Monotone A", false);
        b = m.Config("MONO_B", "Monotone B", false);
        AuthorBranches.Run(m, () => { if (a.Value) b.Value = true; });
        AuthorBranches.Run(m, () => { if (b.Value) a.Value = true; });
    }));
    Check(!a.Value && !b.Value, "Monotone mutual select starts false");
    a.Value = true;
    Check(a.Value && b.Value, "Monotone mutual select settles at both true");
}

// 3. Negative Case 1A: Silent equal-value declarative Computed cycle (A = B, B = A) is caught at initialization with readable chain.
{
    Computed<int> alpha = null!;
    Computed<int> beta = null!;
    var err = ExpectCycle(() => ConvertedConfig.FromModule(new("silent-cycle/CSConfig.cs", m =>
    {
        alpha = m.Computed("ALPHA", "Alpha", () => beta.Value);
        beta = m.Computed("BETA", "Beta", () => alpha.Value);
    })), "silent Computed cycle");
    Check(err.Message.Contains("检测到配置规则循环依赖", StringComparison.Ordinal) &&
          err.Message.Contains("ALPHA -> BETA -> ALPHA", StringComparison.Ordinal) &&
          !err.Message.Contains("@rules/", StringComparison.Ordinal),
          $"Unexpected silent cycle message: {err.Message}");
}

// 4. Negative Case 1B: Divergent 3-node declarative DefaultFrom cycle (N1 -> N2 -> N3 -> N1) reports exact symbol chain.
{
    Config<int> n1 = null!;
    Config<int> n2 = null!;
    Config<int> n3 = null!;
    var err = ExpectCycle(() => ConvertedConfig.FromModule(new("three-cycle/CSConfig.cs", m =>
    {
        n1 = m.Config<int>("NODE_1").Prompt("Node 1").DefaultFrom(() => n2.Value + 1);
        n2 = m.Config<int>("NODE_2").Prompt("Node 2").DefaultFrom(() => n3.Value + 1);
        n3 = m.Config<int>("NODE_3").Prompt("Node 3").DefaultFrom(() => n1.Value + 1);
    })), "3-node DefaultFrom cycle");
    Check(err.Message.Contains("检测到配置规则循环依赖", StringComparison.Ordinal) &&
          err.Message.Contains("NODE_1", StringComparison.Ordinal) &&
          err.Message.Contains("NODE_2", StringComparison.Ordinal) &&
          err.Message.Contains("NODE_3", StringComparison.Ordinal) &&
          !err.Message.Contains("@rules/", StringComparison.Ordinal),
          $"Unexpected 3-node cycle message: {err.Message}");
}

// 5. Negative Case 1C: Runtime-gated DefaultFrom & VisibleWhen cycles roll back cleanly to pre-edit values.
{
    Config<bool> gate = null!;
    Config<int> dynA = null!;
    Config<int> dynB = null!;
    var model = ConvertedConfig.FromModule(new("gated-cycle/CSConfig.cs", m =>
    {
        gate = m.Config("ENABLE_RULE_CYCLE", "Enable Rule Cycle", false);
        dynA = m.Config<int>("DYN_A").Prompt("Dynamic A").DefaultFrom(() => gate.Value ? dynB.Value : 10);
        dynB = m.Config<int>("DYN_B").Prompt("Dynamic B").DefaultFrom(() => gate.Value ? dynA.Value : 10);
    }));
    Check(!gate.Value && dynA.Value == 10 && dynB.Value == 10, "Gated cycle model initializes cleanly");

    var err = ExpectCycle(() => gate.Value = true, "runtime gated DefaultFrom cycle");
    Check(err.Message.Contains("DYN_A -> DYN_B -> DYN_A", StringComparison.Ordinal) ||
          err.Message.Contains("DYN_B -> DYN_A -> DYN_B", StringComparison.Ordinal),
          $"Unexpected gated cycle message: {err.Message}");
    Check(!gate.Value && dynA.Value == 10 && dynB.Value == 10 && model.Find("ENABLE_RULE_CYCLE").Value == "n",
          "Runtime gated DefaultFrom cycle rolled back completely");

    Config<bool> visGate = null!;
    Config<bool> visA = null!;
    Config<bool> visB = null!;
    var visModel = ConvertedConfig.FromModule(new("vis-cycle/CSConfig.cs", m =>
    {
        visGate = m.Config("VIS_GATE", "Vis Gate", false);
        visA = m.Config("VIS_A", "Vis A", true).VisibleWhen(() => !visGate.Value || visB.Value);
        visB = m.Config("VIS_B", "Vis B", true).VisibleWhen(() => !visGate.Value || !visA.Value);
    }));
    var visErr = ExpectCycle(() => visGate.Value = true, "VisibleWhen cycle");
    Check(visErr.Message.Contains("检测到配置规则循环依赖", StringComparison.Ordinal) &&
          visErr.Message.Contains("VIS_A", StringComparison.Ordinal) &&
          visErr.Message.Contains("VIS_B", StringComparison.Ordinal),
          $"Unexpected VisibleWhen cycle message: {visErr.Message}");
    Check(!visGate.Value && visModel.Find("VIS_GATE").Value == "n", "VisibleWhen cycle rolled back cleanly");
}

// 6. Negative Case 2: Imperative .Changed numeric divergence (B = A + 1, A = B + 1) aborts & rolls back cleanly.
{
    Config<int> ping = null!;
    Config<int> pong = null!;
    Config<int> safe = null!;
    var model = ConvertedConfig.FromModule(new("ping-pong/CSConfig.cs", m =>
    {
        ping = m.Config("PING", "Ping", 5);
        pong = m.Config("PONG", "Pong", 6);
        safe = m.Config("SAFE_VAL", "Safe Value", 42);
        ping.Changed += (_, _) => pong.Value = ping.Value + 1;
        pong.Changed += (_, _) => ping.Value = pong.Value + 1;
    }));

    var err = ExpectCycle(() => ping.Value = 10, "numeric .Changed divergence");
    Check(err.Message == "检测到配置联动死循环（事件反复振荡未收敛）：PING -> PONG -> PING",
          $"Unexpected numeric divergence message: {err.Message}");
    Check(ping.Value == 5 && pong.Value == 6 && model.Find("PING").Value == "5" && model.Find("PONG").Value == "6",
          "Numeric .Changed divergence rolled back PING=5 and PONG=6");

    // Verify session remains completely usable after rollback.
    safe.Value = 99;
    Check(safe.Value == 99 && ping.Value == 5 && pong.Value == 6, "Session remains healthy after cycle rollback");
}

// 7. Negative Case 3: Imperative .Changed boolean odd-cycle oscillation (B = A, A = !B) aborts & rolls back immediately.
{
    Config<bool> flip = null!;
    Config<bool> flop = null!;
    var model = ConvertedConfig.FromModule(new("bool-oscillation/CSConfig.cs", m =>
    {
        flip = m.Config("FLIP", "Flip", false);
        flop = m.Config("FLOP", "Flop", false);
        flip.Changed += (_, _) => flop.Value = flip.Value;
        flop.Changed += (_, _) => flip.Value = !flop.Value;
    }));

    var err = ExpectCycle(() => flip.Value = true, "boolean .Changed odd-cycle");
    Check(err.Message == "检测到配置联动死循环（事件反复振荡未收敛）：FLIP -> FLOP -> FLIP",
          $"Unexpected boolean odd-cycle message: {err.Message}");
    Check(!flip.Value && !flop.Value && model.Find("FLIP").Value == "n" && model.Find("FLOP").Value == "n",
          "Boolean .Changed odd-cycle rolled back FLIP=n and FLOP=n");
}

// 8. Negative Case 4: AuthorBranches.Run oscillation (constructor imperative assignment block) aborts & rolls back.
{
    Config<bool> gate = null!;
    Config<bool> brA = null!;
    Config<bool> brB = null!;
    var model = ConvertedConfig.FromModule(new("branch-oscillation/CSConfig.cs", m =>
    {
        gate = m.Config("BRANCH_GATE", "Branch Gate", false);
        brA = m.Config("BRANCH_A", "Branch A", false);
        brB = m.Config("BRANCH_B", "Branch B", false);
        AuthorBranches.Run(m, () => { if (gate.Value && !brB.Value) brA.Value = true; });
        AuthorBranches.Run(m, () => { if (gate.Value && brA.Value) brB.Value = true; });
    }));

    var err = ExpectCycle(() => gate.Value = true, "AuthorBranches.Run oscillation");
    Check(err.Message.Contains("检测到配置规则循环依赖", StringComparison.Ordinal) &&
          err.Message.Contains("BRANCH_A", StringComparison.Ordinal) &&
          err.Message.Contains("BRANCH_B", StringComparison.Ordinal) &&
          err.Message.Contains("branch-oscillation/CSConfig.cs", StringComparison.Ordinal) &&
          !err.Message.Contains("@rules/", StringComparison.Ordinal),
          $"Unexpected AuthorBranches.Run cycle message: {err.Message}");
    Check(!gate.Value && !brA.Value && !brB.Value && model.Find("BRANCH_GATE").Value == "n",
          "AuthorBranches.Run oscillation rolled back BRANCH_GATE=n");
}

Console.WriteLine("All CycleChecks (convergent linkage, declarative cycles, .Changed ping-pong, AuthorBranches oscillation & rollback) passed.");

static ConfigCycleException ExpectCycle(Action action, string label)
{
    try
    {
        action();
        throw new Exception($"Expected ConfigCycleException for {label}, but action succeeded.");
    }
    catch (ConfigCycleException ex)
    {
        return ex;
    }
}

static void Check(bool condition, string message)
{
    if (!condition) throw new Exception(message);
}
