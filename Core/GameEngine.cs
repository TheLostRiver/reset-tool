using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;

namespace Frostbound.Core;

public sealed partial class GameEngine : IDisposable
{
    // This profile is bound to the exact Windows x64 executable, including ASLR.
    public const string SupportedHash = "C2EBBBD2C49F216D484E31A5219BED419EB1E5E7D206D02CBA040A3AB79D90EA";
    public const string ProfileName = "Steam x64 · C2EBBBD2";
    private const int QuestRoot = 0x500ED30, UiRoot = 0x51C4640, SaveRoot = 0x5013950, QuestSessionRoot = 0x4F87C30;
    private const int PlayerRoot = 0x50EC7E8, LocalRoot = 0x50EC750, FoodRoot = 0x500ECA0, ManagerRoot = 0x5011F58;
    private const int QuickResetParamOffset = 0x1B71596, MantleGuardOffset = 0x1195720;
    private static readonly byte[] MantleGuardOriginal = [0x40, 0x53, 0x48, 0x83, 0xEC, 0x40];
    private static readonly (int Offset, byte[] Original)[] BaseLoadCalls =
    [
        (0x1B612BF, [0xE8, 0xFC, 0xC0, 0xFB, 0xFF]),
        (0x1B614EC, [0xE8, 0x7F, 0x55, 0x00, 0x00]),
        (0x1B71825, [0xE8, 0xB6, 0xDA, 0xFF, 0xFF]),
    ];
    private static readonly byte[] Nop5 = [0x90, 0x90, 0x90, 0x90, 0x90];
    private const int ItemStride = 0x768;
    private const int ItemOrderOffset = 0x37FF8;
    private ProcessMemory? memory;
    private long steamBase;
    private int rejectedPid;
    private readonly SemaphoreSlim operation = new(1, 1);
    private readonly CancellationTokenSource lifetime = new();
    private readonly List<(long Address, byte[] Original, byte[] Replacement)> temporaryChanges = [];
    private readonly List<(long Address, byte[] Original, byte[] Replacement)> temporaryCodeChanges = [];
    private long mantleGuardStub;
    private byte[]? mantleGuardPatch;
    private byte[]? pendingFood;
    private ItemPresetSnapshot? pendingItems;
    private int operationSaveSlot = -1;
    private long chatObject;
    private string previousChat = "";
    public GameSnapshot Snapshot { get; private set; } = new(ConnectionState.Waiting);
    public bool Busy { get; private set; }
    public event Action<GameSnapshot>? SnapshotChanged;
    public event Action<bool>? BusyChanged;
    public event Action<string, string>? Logged;
    private ProcessMemory M => memory ?? throw new InvalidOperationException("游戏尚未连接。 / Game is not connected.");
    private long G(int offset) => M.BaseAddress + offset;
    private void Log(string message, string level = "INFO") => Logged?.Invoke(level, message);
    private void Publish(GameSnapshot snapshot) { Snapshot = snapshot; SnapshotChanged?.Invoke(snapshot); }

    public async Task PollAsync(bool retry = false)
    {
        if (Busy) return;
        await operation.WaitAsync(lifetime.Token);
        try {
            if (memory != null && !memory.IsAlive) {
                memory.Dispose(); memory = null; steamBase = 0; pendingFood = null; pendingItems = null;
                chatObject = 0; previousChat = ""; temporaryChanges.Clear(); temporaryCodeChanges.Clear();
                mantleGuardStub = 0; mantleGuardPatch = null;
            }
            if (memory == null) {
                Native.GetWindowThreadProcessId(Native.GetForegroundWindow(), out uint foregroundPid);
                var processes = Process.GetProcessesByName("MonsterHunterWorld").OrderByDescending(p => {
                    try { return (p.Id == foregroundPid ? 4 : 0) + (p.MainWindowHandle != 0 ? 2 : 0); }
                    catch (Exception e) when (e is Win32Exception or InvalidOperationException) { return 0; }
                }).ToArray();
                var process = processes.FirstOrDefault();
                foreach (var extra in processes.Skip(1)) extra.Dispose();
                if (process == null) { rejectedPid = 0; Publish(new(ConnectionState.Waiting)); return; }
                if (process.Id == rejectedPid && !retry) { process.Dispose(); return; }
                Publish(new(ConnectionState.Reading, process.Id, Detail: "正在识别游戏版本… / Identifying the game…"));
                ProcessMemory? candidate = null;
                int pid = process.Id;
                try {
                    candidate = new(process);
                    using var stream = File.OpenRead(candidate.ExecutablePath);
                    var hash = Convert.ToHexString(await SHA256.HashDataAsync(stream, lifetime.Token));
                    if (hash != SupportedHash) {
                        rejectedPid = process.Id;
                        Publish(new(ConnectionState.Unsupported, process.Id, candidate.BaseAddress,
                            "游戏文件版本与当前适配不一致，操作已禁用。 / Unsupported executable.", Build: hash[..12]));
                        Log($"版本校验未通过：SHA256 {hash}", "WARN"); candidate.Dispose(); return;
                    }
                    memory = candidate;
                    var steam = process.Modules.Cast<ProcessModule>().FirstOrDefault(x => x.ModuleName.Equals("steam_api64.dll", StringComparison.OrdinalIgnoreCase));
                    steamBase = steam?.BaseAddress.ToInt64() ?? 0;
                    rejectedPid = 0; Log($"已连接游戏 PID {process.Id}，版本指纹 {hash[..12]}。");
                } catch (Win32Exception e) {
                    rejectedPid = pid; candidate?.Dispose(); process.Dispose();
                    Publish(new(ConnectionState.AccessDenied, pid, Detail: "无法访问游戏进程。请保持工具与游戏的权限级别一致。 / Process access denied."));
                    Log(e.Message, "ERROR"); return;
                } catch { candidate?.Dispose(); process.Dispose(); throw; }
            }
            var previous = Snapshot;
            ReadState();
            // Operations log their own quest start; this records quests started through the game's own flow.
            if (previous.State == ConnectionState.Ready && (previous.QuestState != 2 || previous.Loading) &&
                Snapshot is { QuestState: 2, Loading: false, IsActionable: true })
                Log($"状态指纹（任务开始·未经工具出发）：{RestartFingerprint()}");
        } catch (IOException e) {
            if (memory?.IsAlive == true) Publish(new(ConnectionState.Reading, memory.Process.Id, memory.BaseAddress,
                "等待游戏载入猎人存档。 / Waiting for a hunter save.", Build: ProfileName));
            else { Publish(new(ConnectionState.Waiting)); Log(e.Message, "WARN"); }
        } finally { operation.Release(); }
    }

    private void ReadState()
    {
        long quest = M.Pointer(G(QuestRoot));
        long ui = M.Follow(G(UiRoot), 0x278);
        long load = M.Pointer(ui + 0x20);
        long save = M.Pointer(G(SaveRoot));
        long local = M.Follow(G(LocalRoot), 0x108);
        int slot = M.Int32(save + 0xA0);
        int phase = M.Int32(quest + 0x38);
        if (slot is < 0 or > 2 || phase is < 0 or > 32) throw new IOException("游戏对象状态尚未稳定。");
        int currentQuest = M.Int32(M.Pointer(ui + 0x3C8) + 0x2938);
        uint account = steamBase > 0 ? M.UInt32(steamBase + 0x44878) : 0;
        int localSlot = M.Int32(local + 0x434);
        if (localSlot is >= 0 and <= 2) slot = localSlot;
        bool loading = M.Int32(load + 0x1D04) != 0;
        bool idle = phase switch { 1 => M.Int32(local + 0x1138) != 0, 2 => M.Int32(local + 0xFE0) != 0, _ => true };
        Publish(new(ConnectionState.Ready, M.Process.Id, M.BaseAddress,
            idle ? "" : "请关闭游戏菜单或等待角色就绪。 / Close game menus and wait for the hunter.", phase,
            loading, currentQuest, slot, account, Build: ProfileName, IsActionable: idle));
    }

    public async Task RestartAsync(int selectedQuestId, RestartMode mode, bool wingdrake, bool fastFade)
    {
        await ExecuteAsync("任务重启", async token => {
            EnsureReady();
            long ui = M.Follow(G(UiRoot), 0x278);
            long accept = M.Pointer(ui + 0x3C8);
            int questId = selectedQuestId != 0 ? selectedQuestId : M.Int32(accept + 0x2938);
            if (questId is < 101 or > 67809) throw new InvalidOperationException("请先选择任务，或在游戏中正常受理一次任务。 / Select or accept a quest first.");
            int phase = M.Int32(M.Pointer(G(QuestRoot)) + 0x38);
            if (phase is not (1 or 2 or 4 or 5 or 13)) throw new InvalidOperationException("当前阶段无法重启任务。 / Cannot restart in the current state.");
            if (mode == RestartMode.AcceptOnly && phase is not (1 or 13)) throw new InvalidOperationException("仅受理模式需要先回到据点或探索。 / Accept-only requires a base or expedition.");
            mode = RestartModeForQuest(questId, mode, fastFade);
            using var fade = fastFade ? ChangeFade() : null;
            using var quickResetParam = phase is 2 or 4 or 5 ? ChangeQuickResetParam() : null;
            bool quick = mode == RestartMode.Quick && phase == 2;
            if (mode == RestartMode.Stable) {
                if (phase is 2 or 4 or 5) {
                    await ResetCoreAsync(token);
                    Log("等待返回据点…");
                    await WaitAsync(() => {
                        ReadState();
                        return Snapshot.QuestState is 1 or 13 && !Snapshot.Loading;
                    }, token, 60, "返回据点超时。 / Timed out returning to base.");
                    await WaitAsync(() => IsFieldReady(Snapshot.QuestState),
                        token, 20, "据点尚未准备好，请关闭菜单后重试。 / Base is not ready.");
                }
            } else if (quick) {
                await QuickResetCoreAsync(token);
            }
            await AcceptCoreAsync(questId, wingdrake, mode == RestartMode.AcceptOnly, token);
        });
    }

    public Task ResetAsync(bool fastFade) => ExecuteAsync("任务重置", async token => {
        EnsureReady(); using var fade = fastFade ? ChangeFade() : null;
        using var quickResetParam = ChangeQuickResetParam();
        await ResetCoreAsync(token);
    });

    private async Task ResetCoreAsync(CancellationToken token, bool waitForTransition = true)
    {
        long quest = M.Pointer(G(QuestRoot));
        int phase = M.Int32(quest + 0x38);
        if (phase == 4) {
            M.Float(quest + 0x131A0, 3601f);
            Log("已跳过任务结束倒计时，等待结算。");
            await WaitAsync(() => M.Int32(M.Pointer(G(QuestRoot)) + 0x38) != 4, token, 12, "游戏没有响应结算请求。");
            quest = M.Pointer(G(QuestRoot)); phase = M.Int32(quest + 0x38);
            if (phase == 5) M.Int32(quest + 0x38, 7);
            return;
        }
        if (phase == 5) { M.Int32(quest + 0x38, 7); return; }
        if (phase != 2) throw new InvalidOperationException("没有正在进行的任务可以重置。 / No active quest to reset.");
        if (M.Int32(quest + 0x54) < 2) throw new InvalidOperationException("当前任务界面尚未就绪，暂时无法重置。 / Quest UI is not ready to reset.");
        long window = M.Follow(G(UiRoot), 0x278, 0xA8);
        long callback = M.Pointer(window + 0x260);
        long player = M.Follow(G(PlayerRoot), 0x110);
        long health = M.Pointer(player + 0x7670);
        if (M.Float(health + 0x64) <= 0) {
            M.Int32(quest + 0x58, 6);
            M.Int32(quest + 0x38, 7);
            Log("已处理力尽状态并请求返回。");
            return;
        }
        if (M.Int32(callback + 0x124C) == 0) {
            M.Byte(window + 0x2298, 0xDA);
            await WaitAsync(() => M.Int32(M.Follow(G(UiRoot), 0x278, 0xA8, 0x260) + 0x124C) != 0,
                token, 8, "任务返回窗口没有就绪。 / Return window is not ready.");
            window = M.Follow(G(UiRoot), 0x278, 0xA8); callback = M.Pointer(window + 0x260);
        }
        var batch = new MemoryBatch(M);
        batch.Pointer(window + 0x2A20, G(0x3FC0EE0));
        batch.Pointer(callback + 0xC58, G(0x30CA9B8));
        batch.Pointer(callback + 0xC60, callback + 0x1850);
        batch.Pointer(callback + 0xC90, callback + 0xC58);
        batch.Float(callback + 0xBF0, 12f);
        batch.Int32(callback + 0x1068, 10);
        batch.Int32(window + 0x1D04, 2);
        batch.Byte(window + 0x2298, 0xC9);
        batch.Commit();
        Log("已请求按游戏流程重置任务。");
        if (waitForTransition)
            await WaitAsync(() => { ReadState(); return Snapshot.Loading || Snapshot.QuestState != 2; }, token, 12, "游戏没有响应任务重置。");
    }

    private async Task QuickResetCoreAsync(CancellationToken token)
    {
        Log($"状态指纹（快速重启重置前）：{RestartFingerprint()}");
        using var baseLoadGuard = SuppressBaseLoad();
        await ResetCoreAsync(token, waitForTransition: false);
        Log("快速重启已触发游戏原生任务重置并跳过据点载入，等待清理完成…");
        await WaitAsync(() => M.Int32(M.Pointer(G(QuestRoot)) + 0x38) == 7,
            token, 15, "任务清理超时，已恢复据点载入入口。 / Quick reset teardown timed out.", 20);
        await Task.Delay(20, token);
        M.Int32(M.Pointer(G(QuestRoot)) + 0x38, 2);
        // Restore the three base-load call sites immediately before accepting the next quest.
        baseLoadGuard.Dispose();
        Log("快速重启任务清理完成，已恢复据点载入入口。");
    }

    // Read-only values of restart-flow fields for comparing tool-started and normal quest starts.
    private string RestartFingerprint()
    {
        string Value(Func<string> read) { try { return read(); } catch (IOException) { return "-"; } }
        string Int(Func<long> address) => Value(() => M.Int32(address()).ToString(CultureInfo.InvariantCulture));
        string Real(Func<long> address) => Value(() => M.Float(address()).ToString("0.###", CultureInfo.InvariantCulture));
        string HexByte(Func<long> address) => Value(() => $"0x{M.Byte(address()):X2}");
        long Quest() => M.Pointer(G(QuestRoot));
        long Session() => M.Pointer(G(QuestSessionRoot));
        long Depart() => M.Follow(G(UiRoot), 0x278, 0x3D0);
        return string.Join("，",
            $"任务 {Int(() => M.Pointer(M.Follow(G(UiRoot), 0x278) + 0x3C8) + 0x2938)}",
            $"阶段 {Int(() => Quest() + 0x38)}/{Int(() => Quest() + 0x58)}",
            $"M291C={Real(() => M.Pointer(G(ManagerRoot)) + 0x291C)}",
            $"Q17374={Int(() => Quest() + 0x17374)}", $"Q17378={Int(() => Quest() + 0x17378)}", $"Q68={Int(() => Quest() + 0x68)}",
            $"D2298={HexByte(() => Depart() + 0x2298)}", $"D1D04={Int(() => Depart() + 0x1D04)}",
            $"S_E0={Int(() => Session() + 0xE0)}", $"S_E8={Int(() => Session() + 0xE8)}",
            $"S_F0={Int(() => Session() + 0xF0)}", $"S_F4={Int(() => Session() + 0xF4)}");
    }

    private bool IsFieldReady(int phase)
    {
        long local = M.Follow(G(LocalRoot), 0x108);
        return phase switch {
            1 => M.Int32(local + 0x1138) == 3,
            13 => M.Int32(local + 0x10F0) == 3 || M.Int32(local + 0xFE0) == 1,
            _ => true
        };
    }

    private bool CanQuickRestart()
    {
        long quest = M.Pointer(G(QuestRoot));
        if (M.Int32(quest + 0x54) < 2) {
            Log("当前任务界面尚未就绪，使用稳定重启。 / Quest UI not ready; using stable restart.");
            return false;
        }
        long player = M.Follow(G(PlayerRoot), 0x110);
        if (M.Float(M.Pointer(player + 0x7670) + 0x64) <= 0) {
            Log("当前处于力尽状态，使用稳定重启。 / Hunter fainted; using stable restart.");
            return false;
        }
        if (!EnsureMantleGuardInstalled()) return false;
        foreach (var (offset, original) in BaseLoadCalls) {
            if (!M.Read(G(offset), original.Length).SequenceEqual(original)) {
                Log($"据点载入跳过入口 0x{offset:X} 与已适配基线不一致，改用稳定重启。 / Base-load call site mismatch; using stable restart.", "WARN");
                return false;
            }
        }
        return true;
    }

    private RestartMode RestartModeForQuest(int targetQuest, RestartMode requested, bool fastFade)
    {
        var effective = requested;
        if (effective == RestartMode.Quick && (Snapshot.QuestState is 4 or 5 || Snapshot.QuestState == 2 && !CanQuickRestart()))
            effective = RestartMode.Stable;
        Log($"重启上下文：当前任务 {Snapshot.QuestId:D5} → {targetQuest:D5}，请求 {requested}，采用 {effective}，阶段 {Snapshot.QuestState}，淡入淡出加速 {(fastFade ? "开" : "关")}。");
        return effective;
    }

    private async Task AcceptCoreAsync(int questId, bool wingdrake, bool acceptOnly, CancellationToken token)
    {
        await WaitAsync(() => M.Int32(M.Follow(G(UiRoot), 0x278, 0x20) + 0x1D04) == 0,
            token, 10, "游戏仍在载入中，无法受理任务。 / Game is still loading.", 25);
        long ui = M.Follow(G(UiRoot), 0x278);
        int uiState = M.Int32(M.Pointer(ui + 0x288) + 0x293C);
        if (uiState is 3 or 8)
            throw new InvalidOperationException("当前界面状态无法受理任务，请等待界面切换完成。 / Current UI state blocks quest acceptance.");
        int phase = M.Int32(M.Pointer(G(QuestRoot)) + 0x38);
        if (phase is 1 or 13) {
            await WaitAsync(() => IsFieldReady(phase), token, 15,
                "据点或探索尚未准备好，请关闭菜单后重试。 / Base or expedition is not ready.", 50);
            if (phase == 1) {
                await WaitAsync(() => {
                    long banner = M.Follow(G(UiRoot), 0x278, 0x540);
                    byte state = M.Byte(banner + 0x2298);
                    if (state == 0xC9) { M.Byte(banner + 0x2298, 0xEA); return true; }
                    return state == 0xCA;
                }, token, 8, "据点任务界面尚未就绪，请关闭菜单后重试。 / Base quest banner is not ready.", 50);
            }
        }
        ui = M.Follow(G(UiRoot), 0x278);
        long accept = M.Pointer(ui + 0x3C8), depart = M.Pointer(ui + 0x3D0);
        long currentQuest = M.Pointer(G(QuestRoot));
        long questSession = M.Pointer(G(QuestSessionRoot));
        Log($"状态指纹（工具受理前）：{RestartFingerprint()}");
        var batch = new MemoryBatch(M);
        batch.Int32(accept + 0x292C, questId);
        batch.Int32(accept + 0x2938, questId);
        batch.Float(depart + 0x2AC8, 1f);
        batch.Pointer(depart + 0x2930, G(0x32263D0));
        batch.Pointer(depart + 0x2938, accept);
        batch.Int32(depart + 0x2940, -1);
        batch.Pointer(depart + 0x2968, depart + 0x2930);
        batch.Int32(currentQuest + 0x17374, 0);
        batch.Int32(currentQuest + 0x17378, 0);
        // Reset quest session parameters so stale state does not carry across quest departures.
        batch.Int64(questSession + 0xE0, 0L);
        batch.Int64(questSession + 0xE8, 1L);
        batch.Int64(questSession + 0xF0, 0x0000000200000000L);
        batch.Int64(questSession + 0xF8, 0L);
        batch.Int64(questSession + 0x100, 0L);
        // Trigger the departure UI through the standard dialog state transition.
        batch.Int32(depart + 0x1D04, 2);
        batch.Byte(depart + 0x2298, 0xC9);
        batch.Commit();
        Log($"受理任务 {questId:D5}。");
        await WaitAsync(() => {
            long currentUi = M.Follow(G(UiRoot), 0x278);
            if (M.Int32(M.Pointer(currentUi + 0x3B8) + 0x28F0) != 0) return true;
            if (M.Byte(M.Pointer(currentUi + 0x3D0) + 0x2298) == 0xEA)
                throw new InvalidOperationException("游戏拒绝了任务受理，请确认该任务在当前存档中可用。 / Quest acceptance was rejected.");
            return false;
        }, token, 20, "任务受理超时，请确认该任务在当前存档中可用。 / Quest acceptance timed out.", 50);
        if (acceptOnly) { await VerifyPendingItemsAsync(token); Log("任务已受理，等待手动出发。"); return; }
        Log($"状态指纹（工具出发前）：{RestartFingerprint()}");
        long board = M.Follow(G(UiRoot), 0x278, 0x3B8);
        int mapId = M.Int32(M.Pointer(G(QuestRoot)) + 0x291B0);
        if (mapId is >= 101 and <= 109 && mapId is not (106 or 107)) M.Int32(board + 0x28F8, wingdrake ? 0 : 1);
        // The departure UI consumes this request on the game's own update thread.
        M.Int32(board + 0x28F0, 8);
        // A quick restart begins in phase 2. That old state is not evidence of a completed departure.
        // Keep the food configuration pending until a new loading cycle has actually started and ended.
        await WaitAsync(() => M.Int32(M.Follow(G(UiRoot), 0x278, 0x20) + 0x1D04) != 0,
            token, 30, "任务没有开始载入，请关闭游戏菜单后重试。 / Quest loading did not start.", 25);
        Log("任务载入已开始，等待猎人就绪。");
        await WaitAsync(() => { ReadState(); return Snapshot.QuestState == 2 && !Snapshot.Loading && Snapshot.IsActionable; },
            token, 90, "任务出发超时。 / Quest departure timed out.", 25);
        Log($"状态指纹（任务开始·工具出发）：{RestartFingerprint()}");
        await VerifyPendingItemsAsync(token);
        Log($"任务 {questId:D5} 已出发。");
    }

    public Task ApplyLoadoutAsync(Loadout loadout, bool restartQuest, RestartMode mode, bool wingdrake, bool fastFade) => ExecuteAsync("应用综合套装", async token => {
        loadout.Validate(); EnsureReady(); ReadState();
        if ((restartQuest || loadout.QuestId > 0) && mode == RestartMode.AcceptOnly && Snapshot.QuestState is not (1 or 13))
            throw new InvalidOperationException("仅受理模式需要先回到据点或探索。 / Accept-only requires a base or expedition.");
        if (loadout.SaveSlot >= 0 && loadout.SaveSlot != Snapshot.SaveSlot || loadout.UserId != 0 && loadout.UserId != Snapshot.UserId)
            throw new InvalidOperationException("这个套装属于其他猎人存档，请切换存档或解除绑定。 / This preset belongs to another save.");
        long save = SaveAddress();
        int equipment = ResolveSlot(loadout.EquipmentSlot, loadout.EquipmentName, EquipmentSlots());
        var items = ResolveItemSlot(loadout.ItemSlot, loadout.ItemName, loadout.ItemSlotOrder, ReadItemSlots(save));
        // Read once before the game starts returning or reloading. Keep this operation's selection intact.
        var itemPreset = items != null ? ReadItemPreset(save, items, loadout.LinkRadialMenu) : null;
        bool departRequested = restartQuest || loadout.QuestId > 0;
        int targetQuest = departRequested ? (loadout.QuestId > 0 ? loadout.QuestId : M.Int32(M.Follow(G(UiRoot), 0x278, 0x3C8) + 0x2938)) : 0;
        if (departRequested && targetQuest is < 101 or > 67809)
            throw new InvalidOperationException("请先选择任务，或在游戏中正常受理一次任务。 / Select or accept a quest first.");
        if (departRequested) mode = RestartModeForQuest(targetQuest, mode, fastFade);
        using var fade = departRequested && fastFade ? ChangeFade() : null;
        using var quickResetParam = departRequested && Snapshot.QuestState is 2 or 4 or 5 ? ChangeQuickResetParam() : null;
        if (departRequested && Snapshot.QuestState is 2 or 4 or 5) {
            if (mode == RestartMode.Quick && Snapshot.QuestState == 2) await QuickResetCoreAsync(token);
            else {
                await ResetCoreAsync(token);
                await WaitAsync(() => { ReadState(); return !Snapshot.Loading && Snapshot.QuestState is 1 or 13; }, token, 60, "返回据点超时。");
                await WaitAsync(() => IsFieldReady(Snapshot.QuestState),
                    token, 20, "据点尚未准备好，请关闭菜单后重试。 / Base is not ready.");
            }
            // A return can restore inventory. Prepare this configuration after the return finishes.
            save = SaveAddress();
        }
        var batch = new MemoryBatch(M);
        if (equipment > 0) {
            long record = save + 0x10CCF4 + (equipment - 1) * 0x2B0L;
            if (M.Int32(record) == -1) throw new InvalidOperationException("所选装备套装为空。 / Equipment loadout is empty.");
            var active = M.Read(record, 0x24);
            batch.Add(save + 0xA8, active);
            for (int part = 0; part < 9; part++) {
                if (part == 6) continue;
                int itemId = BitConverter.ToInt32(active, part * 4);
                if (itemId == -1) continue;
                if (itemId is < 0 or > 10000) throw new IOException("装备套装内容无效。 / Invalid equipment record.");
                byte[] jewels = M.Read(record + 0x24 + part * 0xCL, 0xC);
                batch.Add(save + (part < 6 ? 0x41098 : 0xE92E8) + itemId * 0x98L, jewels);
            }
        }
        if (itemPreset != null) AddItemPresetWrites(batch, save, itemPreset);
        long food = M.Pointer(G(FoodRoot));
        byte[] foodValues = FoodBytes(loadout.Food);
        batch.Add(food + 0x19A8, foodValues);
        batch.Commit();
        pendingFood = foodValues;
        pendingItems = itemPreset;
        if (itemPreset != null) Log($"道具预设 {itemPreset.Slot}「{itemPreset.Name}」已准备；转盘{(itemPreset.LinkRadial ? "同步预设" : "保留当前配置")}。");
        Log($"综合套装「{loadout.Name}」已写入当前运行中的猎人配置。装备显示会在下一次场景载入时刷新。");
        if (departRequested) await AcceptCoreAsync(targetQuest, loadout.Wingdrake || wingdrake, mode == RestartMode.AcceptOnly, token);
        else await VerifyPendingItemsAsync(token);
    });

    public Task ApplyFoodAsync(FoodPreset food) => ExecuteAsync("应用猫饭", token => {
        token.ThrowIfCancellationRequested(); food.Validate(); EnsureReady();
        long target = M.Pointer(G(FoodRoot)); var batch = new MemoryBatch(M);
        batch.Add(target + 0x19A8, FoodBytes(food));
        batch.Commit();
        Log("猫饭配置已写入游戏；生命与耐力上限会随场景载入刷新。");
        return Task.CompletedTask;
    });

    private static int ResolveSlot(int number, string name, IReadOnlyList<GameLoadoutSlot> slots)
    {
        if (number > 0) {
            if (!slots.Any(x => x.Number == number)) throw new InvalidOperationException($"套装编号 {number} 不存在或为空。 / Loadout slot is empty.");
            return number;
        }
        if (string.IsNullOrWhiteSpace(name)) return 0;
        var matches = slots.Where(x => x.Name == name).ToList();
        if (matches.Count != 1) throw new InvalidOperationException($"找不到唯一的游戏内套装「{name}」，请指定编号。 / Select a unique slot.");
        return matches[0].Number;
    }

    internal GameLoadoutSlot? ResolveItemSlot(int number, string savedName, ItemSlotOrder numbering, IReadOnlyList<GameLoadoutSlot> slots)
    {
        string name = savedName.Trim();
        if (number == 0 && name.Length == 0) return null;
        var numbered = number > 0 ? slots.FirstOrDefault(slot =>
            (numbering == ItemSlotOrder.Record ? slot.RecordNumber : slot.Number) == number) : null;
        bool oldPlaceholderName = numbering == ItemSlotOrder.Record && name == $"预设套装{number}";
        bool defaultOldName = numbered != null && oldPlaceholderName && numbered.Name == $"预设套装{numbered.Number}";
        if (numbered != null && (name.Length == 0 || numbered.Name == name || defaultOldName)) return numbered;
        if (name.Length > 0 && !oldPlaceholderName) {
            var matches = slots.Where(slot => slot.Name == name).ToArray();
            if (matches.Length == 1) {
                if (number > 0) Log($"道具预设「{name}」的编号已变化，按名称对应到游戏编号 {matches[0].Number}。");
                return matches[0];
            }
        }
        throw new InvalidOperationException("道具预设编号与名称无法确认，请重新读取游戏预设并选择。 / Reselect a matching item preset.");
    }

    private ItemPresetSnapshot ReadItemPreset(long save, GameLoadoutSlot slot, bool? linkRadial)
    {
        long record = save + slot.RecordNumber * (long)ItemStride;
        if (!ItemRecordExists(save, slot.RecordNumber)) throw new InvalidOperationException("所选道具套装为空。 / Item loadout is empty.");
        string name = M.Utf8(record - 0x28, 48);
        if (name.Length == 0) name = $"预设套装{slot.Number}";
        if (name != slot.Name) throw new IOException("道具预设在读取期间发生变化，请重试。 / Item preset changed while reading.");
        bool linked = linkRadial ?? M.Byte(save + 0x140415) == 1;
        var controller = linked ? ReadPresetPalette(record) : ReadActivePalette(save, false);
        var keyboard = linked ? controller : ReadActivePalette(save, true);
        return new(slot.Number, name, ItemValues(M.Read(record - 8, ItemCount * ItemSize)),
            M.Read(record + PresetItemBarOffset, ItemBarSize), controller, keyboard, linked);
    }

    private bool ApplyItemPresetIfChanged(long save, ItemPresetSnapshot preset)
    {
        var batch = new MemoryBatch(M);
        bool changed = AddItemPresetWrites(batch, save, preset);
        batch.Commit(); return changed;
    }

    private async Task VerifyPendingItemsAsync(CancellationToken token)
    {
        if (pendingItems is not { } preset) return;
        await WaitAsync(() => { ReadState(); return Snapshot.CanAct; }, token, 10, "猎人尚未就绪，无法确认道具应用。 / Hunter is not ready for item verification.");
        ApplyItemPresetIfChanged(SaveAddress(), preset);
        await RefreshItemBarAsync(token);
        preset.BarRefreshed = true;
        var consistent = Stopwatch.StartNew();
        await WaitAsync(() => {
            try {
                ReadState();
                if (!Snapshot.CanAct) { consistent.Restart(); return false; }
                if (ApplyItemPresetIfChanged(SaveAddress(), preset)) { consistent.Restart(); return false; }
                // Allow several game frames to confirm that late initialization has stopped restoring old data.
                return consistent.ElapsedMilliseconds >= 150;
            } catch (IOException) { consistent.Restart(); throw; }
        }, token, 5, "道具套装应用未能通过核对，请关闭菜单后重试。 / Item preset could not be verified.", 25);
        Log($"道具预设 {preset.Slot}「{preset.Name}」已核对 24 个道具槽、16 个弹药槽及键鼠/手柄快捷转盘；游戏道具栏已刷新，转盘{(preset.LinkRadial ? "同步预设" : "保持原配置")}。");
    }
    private long SaveAddress()
    {
        long root = M.Pointer(G(SaveRoot)); int slot = M.Int32(root + 0xA0);
        if (slot is < 0 or > 2) throw new IOException("存档索引无效。");
        return M.Pointer(root + 0xA8) + slot * 0x26CC00L;
    }
    public IReadOnlyList<GameLoadoutSlot> EquipmentSlots()
    {
        long save = SaveAddress(); var result = new List<GameLoadoutSlot>();
        for (int slot = 1; slot <= 224; slot++) {
            long record = save + 0x10CBF4 + (slot - 1) * 0x2B0L;
            if (M.Int32(record + 0x100) == -1) continue;
            string name = M.Utf8(record, 48); if (name.Length == 0) name = $"预设套装{slot}";
            result.Add(new(slot, name));
        }
        return result;
    }
    public IReadOnlyList<GameLoadoutSlot> ItemSlots()
    {
        return ReadItemSlots(SaveAddress());
    }
    private IReadOnlyList<GameLoadoutSlot> ReadItemSlots(long save)
    {
        byte[] order = M.Read(save + ItemOrderOffset, 80);
        if (order.Any(index => index >= 80) || order.Distinct().Count() != 80)
            throw new IOException("游戏道具预设顺序尚未稳定，请关闭菜单后重试。 / Item preset order is not ready.");
        var result = new List<GameLoadoutSlot>();
        for (int index = 0; index < order.Length; index++) {
            int number = index + 1, recordNumber = order[index] + 1;
            long record = save + recordNumber * (long)ItemStride;
            if (!ItemRecordExists(save, recordNumber)) continue;
            string name = M.Utf8(record - 0x28, 48);
            if (name.Length == 0) name = $"预设套装{number}";
            result.Add(new(number, name, recordNumber));
        }
        return result;
    }
    public (IReadOnlyList<GameLoadoutSlot> Equipment, IReadOnlyList<GameLoadoutSlot> Items) ReadLoadoutSlots()
    {
        if (Busy) throw new InvalidOperationException("请等待当前操作完成。");
        operation.Wait(); try { EnsureReady(); return (EquipmentSlots(), ItemSlots()); } finally { operation.Release(); }
    }

    public string? ReadChatCommand()
    {
        if (Busy || Snapshot.State != ConnectionState.Ready) return null;
        if (!operation.Wait(0)) return null;
        try {
            long message = M.Follow(G(0x500CE70), 0x220, 0x498, 0x120);
            string text = M.Utf8(message + 0x165, 48);
            if (message == chatObject && text == previousChat) return null;
            bool first = chatObject == 0; chatObject = message; previousChat = text;
            return first || text.Length == 0 ? null : text;
        } catch (IOException) { return null; } finally { operation.Release(); }
    }

    private static byte[] FoodBytes(FoodPreset food)
    {
        int[] values = food.ToArray();
        var bytes = new byte[values.Length * sizeof(int)];
        Buffer.BlockCopy(values, 0, bytes, 0, bytes.Length);
        return bytes;
    }

    private void ApplyPendingConfigurationWhileLoading()
    {
        if (pendingFood == null && pendingItems == null) return;
        try {
            if (operationSaveSlot >= 0 && M.Int32(M.Pointer(G(SaveRoot)) + 0xA0) != operationSaveSlot) return;
            long loading = M.Follow(G(UiRoot), 0x278, 0x20);
            if (M.Int32(loading + 0x1D04) == 0) return;
        } catch (IOException) { return; }
        // Inventory and food objects can become available on different game frames.
        if (pendingItems != null) {
            try { ApplyItemPresetIfChanged(SaveAddress(), pendingItems); }
            catch (IOException) { /* Retry the inventory after its object is ready. */ }
        }
        if (pendingFood != null) {
            try {
                long food = M.Pointer(G(FoodRoot));
                M.Write(food + 0x19A8, pendingFood);
            } catch (IOException) { /* Objects can be replaced while a scene loads. */ }
        }
    }
    private bool EnsureMantleGuardInstalled()
    {
        long target = G(MantleGuardOffset);
        try {
            if (mantleGuardStub != 0 && mantleGuardPatch != null) {
                if (M.Read(target, MantleGuardOriginal.Length).SequenceEqual(mantleGuardPatch)) return true;
                mantleGuardStub = 0; mantleGuardPatch = null;
            }
            byte[] current = M.Read(target, MantleGuardOriginal.Length);
            if (!current.SequenceEqual(MantleGuardOriginal)) {
                Log("衣装载入保护入口与已适配基线不一致，改用稳定重启。 / Mantle guard site mismatch; using stable restart.", "WARN");
                return false;
            }
            long stub = M.AllocateNear(target, 0x1000);
            try {
                long resume = G(MantleGuardOffset + MantleGuardOriginal.Length);
                long relBack = resume - (stub + 17);
                long relToStub = stub - (target + 5);
                if (relBack is < int.MinValue or > int.MaxValue || relToStub is < int.MinValue or > int.MaxValue) {
                    M.FreeMemory(stub);
                    Log("衣装保护跳板超出相对跳转范围，改用稳定重启。 / Mantle guard trampoline out of range; using stable restart.", "WARN");
                    return false;
                }
                byte[] code = [
                    0x48, 0x85, 0xF6,       // test rsi, rsi
                    0x75, 0x01,             // jne +1
                    0xC3,                   // ret
                    0x40, 0x53,             // push rbx
                    0x48, 0x83, 0xEC, 0x40, // sub rsp, 0x40
                    0xE9, 0, 0, 0, 0        // jmp resume
                ];
                Buffer.BlockCopy(BitConverter.GetBytes((int)relBack), 0, code, 13, 4);
                M.WriteExecutable(stub, code);
                byte[] patch = [0xE9, 0, 0, 0, 0, 0x90];
                Buffer.BlockCopy(BitConverter.GetBytes((int)relToStub), 0, patch, 1, 4);
                M.WriteCode(target, patch);
                mantleGuardStub = stub;
                mantleGuardPatch = patch;
                Log("已启用任务重置衣装空指针保护。");
                return true;
            } catch {
                M.FreeMemory(stub);
                throw;
            }
        } catch (Exception e) when (e is IOException or Win32Exception) {
            Log($"衣装空指针保护未能安装，改用稳定重启：{e.Message}", "WARN");
            return false;
        }
    }

    private async Task RestoreMantleGuardAsync()
    {
        long stub = mantleGuardStub;
        byte[]? patch = mantleGuardPatch;
        mantleGuardStub = 0;
        mantleGuardPatch = null;
        if (stub == 0) return;
        try {
            if (memory?.IsAlive == true && patch != null) {
                long target = G(MantleGuardOffset);
                if (M.Read(target, MantleGuardOriginal.Length).SequenceEqual(patch))
                    M.WriteCode(target, MantleGuardOriginal);
                await Task.Delay(50);
                M.FreeMemory(stub);
            }
        } catch (Exception e) when (e is IOException or Win32Exception) {
            Log($"衣装空指针保护恢复失败：{e.Message}", "WARN");
        }
    }

    private IDisposable SuppressBaseLoad()
    {
        RestoreCodeChanges(temporaryCodeChanges.Where(c => BaseLoadCalls.Any(b => G(b.Offset) == c.Address)).ToArray());
        foreach (var (offset, original) in BaseLoadCalls) {
            if (!M.Read(G(offset), original.Length).SequenceEqual(original))
                throw new InvalidOperationException($"据点载入入口 0x{offset:X} 状态异常，已中止跳过据点载入。 / Base-load call site mismatch.");
        }
        var applied = new List<(long Address, byte[] Original, byte[] Replacement)>();
        try {
            foreach (var (offset, original) in BaseLoadCalls) {
                long address = G(offset);
                var entry = (address, original, Nop5);
                applied.Add(entry);
                temporaryCodeChanges.Add(entry);
                M.WriteCode(address, Nop5);
            }
        } catch {
            RestoreCodeChanges(applied);
            throw;
        }
        return new RestoreScope(() => RestoreCodeChanges(applied));
    }

    private IDisposable ChangeQuickResetParam()
    {
        long address = G(QuickResetParamOffset);
        var original = BitConverter.GetBytes(4);
        var replacement = BitConverter.GetBytes(5);
        var applied = new List<(long Address, byte[] Original, byte[] Replacement)>();
        try {
            byte[] current = M.Read(address, 4);
            if (current.SequenceEqual(original)) {
                var entry = (address, original, replacement);
                applied.Add(entry);
                temporaryCodeChanges.Add(entry);
                M.WriteCode(address, replacement);
            }
        } catch (Exception e) when (e is IOException or Win32Exception) {
            RestoreCodeChanges(applied);
            Log($"快速重置参数未能应用，将按原流程继续：{e.Message}", "WARN");
        }
        return new RestoreScope(() => RestoreCodeChanges(applied));
    }

    private void RestoreCodeChanges(IEnumerable<(long Address, byte[] Original, byte[] Replacement)> changes)
    {
        foreach (var change in changes.Reverse().ToArray()) {
            try {
                if (memory?.IsAlive == true && M.Read(change.Address, change.Replacement.Length).SequenceEqual(change.Replacement))
                    M.WriteCode(change.Address, change.Original);
                temporaryCodeChanges.Remove(change);
            } catch (Exception e) when (e is IOException or Win32Exception) {
                Log($"代码入口 0x{change.Address:X} 恢复失败，将在退出时重试：{e.Message}", "WARN");
            }
        }
    }

    private IDisposable ChangeFade()
    {
        var changes = new List<(long Address, byte[] Original, byte[] Replacement)>();
        RestoreFadeChanges(temporaryChanges.ToArray());
        if (temporaryChanges.Count > 0) {
            Log("淡入淡出参数仍在等待恢复，本次使用原流程速度。 / Fade restoration is pending; using the normal flow.", "WARN");
            return new RestoreScope(() => RestoreFadeChanges(temporaryChanges.ToArray()));
        }
        try {
            foreach (var (offset, expected) in new[] { (0x2FC6A1C, 1.4f), (0x33F4F58, .5f) }) {
                var address = G(offset); var original = M.Read(address, 4);
                if (!original.SequenceEqual(BitConverter.GetBytes(expected))) {
                    Log($"淡入淡出参数 0x{offset:X} 与已适配的原值不同，跳过本参数加速。 / Fade parameter differs from the supported baseline; leaving it unchanged.", "WARN");
                    continue;
                }
                var replacement = BitConverter.GetBytes(.1f);
                changes.Add((address, original, replacement)); temporaryChanges.Add((address, original, replacement));
                M.WriteProtectedData(address, replacement);
            }
        } catch (Exception e) when (e is IOException or Win32Exception) {
            RestoreFadeChanges(changes);
            Log($"缩短淡入淡出未能应用，将按原速度继续任务操作：{e.Message}", "WARN");
        }
        return new RestoreScope(() => RestoreFadeChanges(changes));
    }
    private void RestoreFadeChanges(IEnumerable<(long Address, byte[] Original, byte[] Replacement)> changes)
    {
        foreach (var change in changes.Reverse().ToArray()) {
            try {
                if (memory?.IsAlive == true && M.Read(change.Address, 4).SequenceEqual(change.Replacement))
                    M.WriteProtectedData(change.Address, change.Original);
                temporaryChanges.Remove(change);
            } catch (Exception e) when (e is IOException or Win32Exception) {
                Log($"淡入淡出参数恢复失败，将在后续操作或退出时重试：{e.Message}", "WARN");
            }
        }
    }
    private void EnsureReady()
    {
        if (!M.IsAlive) throw new IOException("游戏进程已退出。 / Game has exited.");
        ReadState(); if (!Snapshot.CanAct) throw new InvalidOperationException(Snapshot.Detail.Length > 0 ? Snapshot.Detail : "游戏当前无法操作，请等待载入完成。 / Game is not ready for this action.");
        if (operationSaveSlot < 0) operationSaveSlot = Snapshot.SaveSlot;
    }
    public void ActivateGame()
    {
        try {
            if (memory?.IsAlive != true) return;
            nint window = memory.Process.MainWindowHandle;
            if (window != 0) { Native.ShowWindow(window, 9); Native.SetForegroundWindow(window); }
        } catch (InvalidOperationException) { }
    }
    private async Task ExecuteAsync(string title, Func<CancellationToken, Task> action)
    {
        if (!await operation.WaitAsync(0)) throw new InvalidOperationException("已有操作正在进行，请等待完成。 / An operation is already running.");
        Busy = true; BusyChanged?.Invoke(true);
        operationSaveSlot = -1;
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
        timeout.CancelAfter(TimeSpan.FromMinutes(3));
        try { Log($"开始：{title}。"); await action(timeout.Token); Log($"完成：{title}。"); }
        catch (OperationCanceledException) { Log($"{title} 已取消或超时。", "WARN"); throw; }
        catch (Exception e) { Log($"{title}失败：{e.Message}", "ERROR"); throw; }
        finally { pendingFood = null; pendingItems = null; operationSaveSlot = -1; Busy = false; BusyChanged?.Invoke(false); operation.Release(); }
    }
    private async Task WaitAsync(Func<bool> condition, CancellationToken token, int seconds, string error, int pollMilliseconds = 100)
    {
        var watch = Stopwatch.StartNew();
        while (watch.Elapsed.TotalSeconds < seconds) {
            token.ThrowIfCancellationRequested();
            if (!M.IsAlive) throw new IOException("游戏进程已退出。 / Game has exited.");
            try {
                if (operationSaveSlot >= 0 && M.Int32(M.Pointer(G(SaveRoot)) + 0xA0) != operationSaveSlot)
                    throw new InvalidOperationException("猎人存档已切换，操作已停止。 / Hunter save changed; operation stopped.");
                ApplyPendingConfigurationWhileLoading();
                if (condition()) return;
            } catch (IOException) { }
            await Task.Delay(pollMilliseconds, token);
        }
        throw new TimeoutException(error);
    }
    public async Task StopAsync()
    {
        lifetime.Cancel(); await operation.WaitAsync();
        try {
            RestoreCodeChanges(temporaryCodeChanges.ToArray());
            temporaryCodeChanges.Clear();
            await RestoreMantleGuardAsync();
            RestoreFadeChanges(temporaryChanges.ToArray());
            temporaryChanges.Clear(); memory?.Dispose(); memory = null;
        } finally { operation.Release(); }
    }
    public void Dispose() { memory?.Dispose(); lifetime.Dispose(); operation.Dispose(); }
    private sealed class RestoreScope(Action restore) : IDisposable
    {
        private int disposed;
        public void Dispose() { if (Interlocked.Exchange(ref disposed, 1) == 0) restore(); }
    }
}

internal sealed class MemoryBatch(ProcessMemory memory)
{
    private readonly List<(long Address, byte[] Value, byte[] Original)> writes = [];
    public void Add(long address, byte[] value) => writes.Add((address, value, memory.Read(address, value.Length)));
    public void Int32(long address, int value) => Add(address, BitConverter.GetBytes(value));
    public void Int64(long address, long value) => Add(address, BitConverter.GetBytes(value));
    public void Float(long address, float value) => Add(address, BitConverter.GetBytes(value));
    public void Pointer(long address, long value) => Add(address, BitConverter.GetBytes(value));
    public void Byte(long address, byte value) => Add(address, [value]);
    public void Commit()
    {
        int applied = 0;
        try { foreach (var write in writes) { memory.Write(write.Address, write.Value); applied++; } }
        catch (Exception failure) {
            Exception? rollbackFailure = null;
            for (int i = applied - 1; i >= 0; i--) {
                try { if (memory.Read(writes[i].Address, writes[i].Value.Length).SequenceEqual(writes[i].Value)) memory.Write(writes[i].Address, writes[i].Original); }
                catch (IOException e) { rollbackFailure = e; }
            }
            if (rollbackFailure != null) throw new AggregateException("写入失败且部分回退失败。 / Write and rollback failed.", failure, rollbackFailure);
            throw;
        }
    }
}
