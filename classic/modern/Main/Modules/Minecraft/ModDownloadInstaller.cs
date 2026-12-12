// SPDX-License-Identifier: MPL-2.0
// Copyright (c) 2026 PCL Living Fork contributors.
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Security.Cryptography;
using MeloongCore;
using PCLCS;

namespace PCL;

internal static class ModDownloadInstaller {
    internal sealed record PreparedFile(ResourceProjectModelData Project, ResourceVersion Version, string Target, bool Dependency) {
        internal bool RequiredForBatch { get; init; }
    }
    internal sealed record StagedFile(PreparedFile Item, string Payload);

    internal static Func<string> DownloadCache = () => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "PCLLivingFork", "Cache", "ModDownloads");
    private static string Key(string path) => Path.GetFullPath(PathUtils.RemoveExtendedPrefix(path)).TrimEnd('\\','/');
    internal static bool MatchesVerifiedProject(string path, ResourceProjectModelData project, CancellationToken token) {
        var entry = LocalResourceLoaders.LocalResourceLoader.Output?.ToArray().FirstOrDefault(mod => mod is not null &&
            string.Equals(Key(mod.StorageKey),Key(path),StringComparison.OrdinalIgnoreCase));
        var cached = entry?.Project; string expected = entry?.ProjectVersion?.Hash;
        if (cached is null || cached.Platform != project.Platform || string.IsNullOrWhiteSpace(cached.Id) || string.IsNullOrWhiteSpace(project.Id) ||
            ResourceProjectKey.Get(cached.Platform,cached.Id) != ResourceProjectKey.Get(project.Platform,project.Id) || string.IsNullOrWhiteSpace(expected)) return false;
        using HashAlgorithm hash = expected.Length switch { 40 => SHA1.Create(),64 => SHA256.Create(),128 => SHA512.Create(),32 => MD5.Create(),_ => null };
        if (hash is null) return false;
        using var stream = File.OpenRead(path); byte[] buffer = new byte[65536]; int count;
        while ((count=stream.Read(buffer,0,buffer.Length))>0) { token.ThrowIfCancellationRequested();hash.TransformBlock(buffer,0,count,buffer,0); }
        hash.TransformFinalBlock(Array.Empty<byte>(),0,0);
        return Convert.ToHexString(hash.Hash).Equals(expected,StringComparison.OrdinalIgnoreCase);
    }
    internal static IReadOnlyCollection<string> ReadIds(string path, ModDependencyInspector.InspectionContext context, CancellationToken token) {
        var report = ModDependencyInspector.ReadSingleArchive(path, context, token);
        if (report.MetadataIncomplete || report.Mods.Any(mod => mod.IncompatibleLoader)) return null;
        return report.Mods.Where(mod => !mod.IsNested && !mod.IsBuiltin && !mod.IsMetadataOnly && !string.IsNullOrWhiteSpace(mod.Id))
            .Select(mod => mod.Id).Distinct(StringComparer.Ordinal).ToArray();
    }
    private static ModMinecraft.McInstance Owner(string target, ModMinecraft.McInstance preferred) {
        string root = Path.GetDirectoryName(Key(target));
        IEnumerable<ModMinecraft.McInstance> candidates = new[] { preferred, ModMinecraft.McInstanceSelected }
            .Concat(ModMinecraft.McInstanceList.Values.SelectMany(items => items)).Where(instance => instance is not null).Distinct();
        return candidates.FirstOrDefault(instance => instance.IsLoaded && string.Equals(Key(Path.Combine(instance.PathIndie,"mods")),root,StringComparison.OrdinalIgnoreCase));
    }
    private static ModDependencyInspector.InspectionContext Context(ModMinecraft.McInstance owner, ResourceVersion version) {
        if (owner is not null) return ModDependencyInspector.ContextForInstance(owner);
        var context = new ModDependencyInspector.InspectionContext { MinecraftVersion = version.GameVersions?.FirstOrDefault(), IgnoreJavaRequirements = true };
        if (version.ModLoaders.HasFlag(ModLoaders.Fabric)) context.LoaderVersions["fabricloader"] = "";
        if (version.ModLoaders.HasFlag(ModLoaders.Forge)) context.LoaderVersions["forge"] = "";
        if (version.ModLoaders.HasFlag(ModLoaders.NeoForge)) context.LoaderVersions["neoforge"] = "";
        context.LoaderKnown = context.LoaderVersions.Count > 0;
        return context;
    }
    internal static ModLoader.LoaderTask<string,string> CreateInstallTask(ResourceProjectModelData project, ResourceVersion version, string payload, string target, ModMinecraft.McInstance owner, bool enableDependency = false) =>
        CreateCheckedInstallTask(project, version, payload, target, owner, enableDependency, null);

    private static ModLoader.LoaderTask<string,string> CreateCheckedInstallTask(ResourceProjectModelData project, ResourceVersion version,
        string payload, string target, ModMinecraft.McInstance owner, bool enableDependency, Func<bool> approved) {
        var context = Context(owner,version);
        return new ModLoader.LoaderTask<string,string>("检查并替换已有模组", task => {
            if (approved is not null && !approved()) { task.Output = target; return; }
            CancellationToken token = task.CreateCancellationToken();
            ModFileInstallResult result = null;
            Exception failure = null;
            // The worker owns the synchronous mutation and rollback. Canceling the UI task
            // signals its token, but cannot release the instance lease before rollback drains.
            var worker = new RedoableWorker(() => {
                result = new ModFileInstall((path,ct) => ReadIds(path,context,ct),(path,ct)=>MatchesVerifiedProject(path,project,ct)) {
                    CleanupWarning = error => Logger.Warn(error,"清理已完成的 Mod 安装事务副本失败")
                }.Install(payload,target,token,
                    (done,total) => task.Progress = total == 0 ? 0 : Math.Min(0.99, (double)done/total), enable: enableDependency);
            });
            worker.Failed += error => failure = error;
            string lockedPath = owner?.PathVersion ?? Path.GetDirectoryName(Path.GetFullPath(target));
            bool acquired = false;
            try {
                while (!(acquired = ModMinecraft.McInstanceLock.TryAcquire(worker,lockedPath))) { token.ThrowIfCancellationRequested(); Thread.Sleep(50); }
                token.ThrowIfCancellationRequested(); worker.Start(); worker.WaitIfRunning();
                if (failure is not null) throw failure;
                token.ThrowIfCancellationRequested();
                if (!worker.LastSucceeded || result is null) throw new IOException("模组安装未完成，原文件已保留。");
                task.Output = result.Destination;
                ModBase.RunInUi(() => {
                    if(result.ReplacedFiles>0) ModMain.Hint($"已安装，并替换 {result.ReplacedFiles} 个同一模组的已有文件。",ModMain.HintType.Green);
                    if (PageInstanceLeft.Instance is { } displayed &&
                        PathUtils.IsSame(Path.GetDirectoryName(result.Destination), Path.Combine(displayed.PathIndie, "mods")))
                        ModMain.FrmInstanceMod?.LoaderRun(ModLoader.LoaderFolderRunType.ForceRun);
                });
            } finally { if (acquired) ModMinecraft.McInstanceLock.Release(worker,lockedPath); }
        }) { ProgressWeight = 1, InterruptOnCancel = false, Block = true };
    }
    internal static void Start(ResourceProjectModelData project, ResourceVersion version, string target, ResourceDownloadReason reason, ModMinecraft.McInstance preferred) {
        if (!ModModpackMode.ConfirmModAction("安装 Mod")) return;
        var owner = Owner(target, preferred);
        if (owner is null && !Settings.Get<bool>("ToolDownloadModDependencies")) {
            StartPrepared(project, version, target, reason, owner);
            return;
        }
        if (owner is not null && ModDownloadCompatibility.Enabled) ModMain.Hint("正在检查与实例中 Mod 的兼容性……");
        else if (Settings.Get<bool>("ToolDownloadModDependencies")) ModMain.Hint("正在检查模组必需前置……");
        ModBase.RunInNewThread(() => {
            try { PrepareAndStart(project, version, target, reason, owner); }
            catch (Exception error) { Logger.Error(error, "检查模组兼容性失败", LogBehavior.Toast); }
        }, "检查模组兼容性");
    }
    internal static void PrepareAndStart(ResourceProjectModelData project, ResourceVersion version, string target,
        ResourceDownloadReason reason, ModMinecraft.McInstance owner) {
        if (owner is not null && owner.Version.Reliable &&
            ((version.ExactGameVersions is { Count: > 0 } games && !games.Contains(owner.Version.VanillaName, StringComparer.OrdinalIgnoreCase)) ||
             (version.ModLoaders != ModLoaders.None && (version.ModLoaders & owner.Version.ModLoaders) == 0))) {
            ModBase.RunInUiWait(() => ModMain.MyMsgBox(
                $"这个文件不支持 {owner.Name} 的 Minecraft {owner.Version.VanillaName} 或模组加载器。请选择适用的 Mod 版本。",
                "模组版本不兼容", "确定", IsWarn: true));
            return;
        }
        var plan = Settings.Get<bool>("ToolDownloadModDependencies")
            ? ModDownloadDependencies.Prepare(project, version, target, owner, CancellationToken.None) : null;
        if (plan is not null) {
            var choice = ModBase.RunInUiWait(() => ModDownloadDependencies.Confirm(plan));
            if (choice == ModDependencyDownloadChoice.Cancel) return;
            if (choice != ModDependencyDownloadChoice.WithDependencies) plan = null;
        }
        if (owner is null || !ModDownloadCompatibility.Enabled) {
            ModBase.RunInUi(() => StartPrepared(project, version, target, reason, owner, plan));
            return;
        }

        var items = PrepareFiles(project, version, target, plan);
        string folder = Path.GetDirectoryName(Path.GetFullPath(target));
        var check = new ModDownloadCompatibility(folder, owner, CancellationToken.None);
        var declarations = check.ReadOnline(items, CancellationToken.None);
        if (check.FindConflict(items, declarations, CancellationToken.None, allowMissingForNew: plan is null) is { } conflict) {
            ModBase.RunInUiWait(() => ModMain.MyMsgBox(conflict.Message, "模组安装会引入冲突", "确定", IsWarn: true));
            return;
        }

        if (check.InstalledMetadataIncomplete || declarations.Values.Any(ModDownloadCompatibility.IsUnverified)) {
            int proceed = ModBase.RunInUiWait(() => ModMain.MyMsgBox(
                "部分 Mod 的声明只能在下载后核对。可以继续下载，已确认有冲突的文件会在写入实例前拦下。",
                "模组兼容性待复核", "继续下载", "取消"));
            if (proceed != 1) return;
        }
        ModBase.RunInUi(() => StartPreparedFiles("Mod 下载：" + project.TranslatedName + " ", items,
            plan?.Dependencies.Where(item => item.Installed).ToArray() ?? [], reason, owner,
            plan?.MinecraftVersion, plan?.Loader ?? ModLoaders.None, (staged, token) => {
                var current = new ModDownloadCompatibility(folder, owner, token);
                if (current.FindConflict(items, current.ReadDownloaded(staged, token), token, downloaded: true, allowMissingForNew: plan is null) is { } problem)
                    throw new IOException("未安装 Mod，下载后复核发现冲突：" + problem.Message);
                return items.Select(item => item.Target).ToHashSet(StringComparer.OrdinalIgnoreCase);
            }));
    }

    private static List<PreparedFile> PrepareFiles(ResourceProjectModelData project, ResourceVersion version, string target,
        ModDownloadDependencyPlan<ResourceVersion> plan) {
        if (plan is not null && !plan.CanInstall) throw new IOException("前置安装计划尚有未解决的问题，请重新确认。");
        var items = new List<PreparedFile>();
        if (plan is not null) foreach (var item in plan.Dependencies.Where(item => !item.Installed))
            items.Add(new(item.Project, item.Version, Path.Combine(Path.GetDirectoryName(Path.GetFullPath(target)), item.Version.FileName), true));
        items.Add(new(project, version, target, false));
        return items;
    }

    internal static ModLoader.LoaderCombo<string> StartPrepared(ResourceProjectModelData project, ResourceVersion version, string target,
        ResourceDownloadReason reason, ModMinecraft.McInstance owner, ModDownloadDependencyPlan<ResourceVersion> plan = null) =>
        StartPreparedFiles("Mod 下载：" + project.TranslatedName + " ", PrepareFiles(project, version, target, plan),
            plan?.Dependencies.Where(item => item.Installed).ToArray() ?? [], reason, owner, plan?.MinecraftVersion, plan?.Loader ?? ModLoaders.None);

    internal static ModLoader.LoaderCombo<string> StartPreparedFiles(string title, IReadOnlyList<PreparedFile> items,
        IReadOnlyList<ModDownloadDependency<ResourceVersion>> installed, ResourceDownloadReason reason,
        ModMinecraft.McInstance owner, string minecraft, ModLoaders loaderKind,
        Func<IReadOnlyList<StagedFile>, CancellationToken, IReadOnlySet<string>> verify = null) {
        if (items.Select(item => Path.GetFullPath(item.Target)).Distinct(StringComparer.OrdinalIgnoreCase).Count() != items.Count)
            throw new IOException("不同模组使用了相同的目标文件名，请分别选择保存位置。");
        string cacheRoot = Path.GetFullPath(DownloadCache());
        string stage = Path.Combine(cacheRoot,Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(stage);
        var files = new List<ModNet.NetFile>();
        var tasks = new List<ModLoader.LoaderBase>();
        var staged = new List<StagedFile>();
        IReadOnlySet<string> approved = null;
        for (int index = 0; index < items.Count; index++) {
            var item = items[index]; string payload = Path.Combine(stage, index + Path.GetExtension(item.Target));
            files.Add(item.Version.ToNetFile(payload, item.Dependency ? ResourceVersion.DownloadReason.Dependency : (ResourceVersion.DownloadReason)(int)reason,
                minecraft, loaderKind));
            if (verify is not null) staged.Add(new(item, payload));
            tasks.Add(CreateCheckedInstallTask(item.Project, item.Version, payload, item.Target, owner, item.Dependency || item.RequiredForBatch,
                verify is null ? null : () => approved.Contains(item.Target)));
        }
        if (installed.Count > 0) tasks.Insert(0,
            new ModLoader.LoaderTask<string,string>("复核已安装前置", task => {
                var hashes = new ModDownloadDependencies.InstalledHashes(Path.GetDirectoryName(Path.GetFullPath(items[0].Target)));
                foreach (var item in installed)
                    if (!hashes.Contains(item.Version, task.CreateCancellationToken())) throw new IOException("前置 " + item.Name + " 在确认后发生变化，请重新下载。");
            }) { InterruptOnCancel = false, Block = true });
        if (verify is not null) tasks.Insert(0, new ModLoader.LoaderTask<string, string>("复核 Mod 兼容性", task => {
            approved = verify(staged, task.CreateCancellationToken());
        }) { InterruptOnCancel = false, Block = true });
        tasks.Insert(0, new ModNet.LoaderDownload("下载模组及必需前置", files) { ProgressWeight = 6, Block = true });
        var loader = new ModLoader.LoaderCombo<string>(title, tasks) {
            OnStateChanged = ModDownloadLib.LoaderStateChangedHintOnly
        };
        // This guard also drains an install still rolling back after the combo is canceled.
        var cleanup = new RedoableWorker(LoaderFileOperation.CreateWorkload(loader,""));
        cleanup.Stopped += () => {
            try {
                string full=Path.GetFullPath(stage);
                if (Path.GetDirectoryName(full)!=Path.GetFullPath(cacheRoot) || !Guid.TryParseExact(Path.GetFileName(full),"N",out _)) throw new IOException("无效的 Mod 下载暂存目录。");
                if (Directory.Exists(full) && (File.GetAttributes(full)&FileAttributes.ReparsePoint)==0) Directory.Delete(full,true);
            } catch(Exception error) { Logger.Warn(error,"清理 Mod 下载暂存失败"); }
        };
        cleanup.Start(); ModLoader.LoaderTaskbarAdd(loader);
        ModMain.FrmMain?.BtnExtraDownload.ShowRefresh(); ModMain.FrmMain?.BtnExtraDownload.Ribble();
        return loader;
    }
}
