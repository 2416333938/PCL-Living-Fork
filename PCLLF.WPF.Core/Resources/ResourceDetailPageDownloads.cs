using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Windows;
using Microsoft.VisualBasic;
using MeloongCore;
using MeloongCore.Extensions;
using Newtonsoft.Json.Linq;

namespace PCLCS;

public sealed partial class ResourceDetailPageController<TProject, TVersion, TCard, TResourceItem, TInstance, TState, TInstanceCard, TLoader, TNetFile, TAnimation> {
    private static string SafeDisplay(string name) => name.Replace("\\", "＼").Replace("/", "／").Replace("|", "｜").Replace(":", "：").Replace("<", "＜").Replace(">", "＞").Replace("*", "＊").Replace("?", "？").Replace("\"", "").Replace("： ", "：");
    public void InstallClick(FrameworkElement sender, EventArgs args) {
        try {
            TVersion file = (TVersion)sender.Tag;
            var project = Project;
            string name = project.Platform + " 整合包下载：" + project.TranslatedName + " ";
            string packName = SafeDisplay(project.TranslatedName!.Replace(".zip", "").Replace(".rar", "").Replace(".mrpack", ""));
            string minecraftFolder = download.MinecraftFolder();
            string versions = Path.Combine(minecraftFolder, "versions");
            DownloadNameValidator validator = download.NameValidator(versions);
            if (!Same(validator.Validate(packName), "")) packName = "";
            string? instanceName = validator.Prompt(packName);
            if (string.IsNullOrEmpty(instanceName)) return;
            string logo = host.HeaderLogo(ResourceItem!);
            var source = new JObject {
                ["platform"] = project.Platform.ToString(), ["project"] = project.Id, ["version"] = file.Id
            };
            string archiveName = project.Platform == ResourcePlatforms.CurseForge ? "modpack.zip" : "modpack.mrpack";
            TLoader prepare = download.Loaders.NewTask<int, string>("下载整合包文件", task => {
                CancellationToken cancellation = task.Cancellation();
                cancellation.ThrowIfCancellationRequested();
                string archive = Path.Combine(download.RequestTempFolder(), archiveName);
                TLoader? installer = null;
                bool handedOff = false;
                try {
                    var fileToDownload = download.NetFile(file, archive, ResourceDownloadReason.Standalone, file.GameVersions.FirstOrDefault(), file.ModLoaders);
                    download.DownloadPackArchive(fileToDownload, cancellation, task.ProgressProvider(0, .99));
                    cancellation.ThrowIfCancellationRequested();
                    download.InstallPack(archive, instanceName, FileUtils.Exists(logo) ? logo : null,
                        source, minecraftFolder, created => installer = created);
                    handedOff = true;
                } finally {
                    // The callback records the installer before it starts, including a partial handoff.
                    try {
                        if (installer is not null && (!handedOff || cancellation.IsCancellationRequested))
                            download.CancelPackInstall(installer);
                    } finally {
                        _ = download.ReleasePackArchive(archive, installer);
                    }
                }
            }, new MinecraftDownloadLoaderSettings());
            // Keep ownership in this worker until the download has finished draining.
            download.InterruptOnCancel(prepare, false);
            TLoader loader = download.Loaders.Combo<string>(name, [prepare], new MinecraftDownloadLoaderSettings());
            download.Loaders.OnStateChanged(loader, current => {
                int state = download.Loaders.State(current);
                if (state == download.States.Failed) download.Hint(download.Loaders.Name(current) + "失败：" + download.Loaders.Error(current)!.GetDisplay(false), 1);
                else if (state == download.States.Canceled) download.Hint(download.Loaders.Name(current) + "已取消！", 0);
            });
            download.Loaders.Start(loader, PathUtils.AddSlashSuffix(Path.Combine(versions, instanceName)));
            download.Loaders.AddTaskbar<string>(loader);
            download.RefreshDownload(); download.TaskManager();
        } catch (Exception error) { Logger.Error(error, "下载资源整合包失败"); }
    }

    private bool InstanceSuitable(TVersion file, TInstance instance, ModLoaders allowedLoaders) {
        if (!instance.IsLoaded) instance.Load();
        if (file.ResourceType == ResourceTypes.Mod || file.ResourceType == ResourceTypes.DataPack) {
            if (!file.GameVersions.Any(version => {
                bool fileSnapshot = version.Contains("预览版") || !version.Contains(".");
                bool instanceSnapshot = instance.Version.VanillaName.Contains("snapshot") || !instance.Version.VanillaName.Contains(".");
                if (fileSnapshot != instanceSnapshot) return false;
                if (!fileSnapshot && !instanceSnapshot) return Same(version, instance.Version.VanillaName);
                bool fileNew = version.Contains(".") && Conversion.Val(version.BeforeFirst(".")) > 1, instanceNew = instance.Version.Drop > 250;
                if (fileNew != instanceNew) return false;
                if (fileNew && instanceNew) return Same(version.BeforeFirst(" "), instance.Version.VanillaName.BeforeFirst("-"));
                return version.Contains("w") && instance.Version.VanillaName.Contains("w") ? Same(version, instance.Version.VanillaName) : true;
            })) return false;
        }
        return allowedLoaders == ModLoaders.None || allowedLoaders.Flags().Intersect(instance.Version.ModLoaders.Flags()).Any();
    }
    public void SaveClick(object sender, EventArgs args) {
        FrameworkElement element = (FrameworkElement)sender;
        TVersion file = (TVersion)(host.IsVersionRow(element) ? element : (FrameworkElement)element.Parent).Tag;
        download.RunInNewThread(() => {
            try {
                string? description = file.ResourceType switch { ResourceTypes.ModPack => "整合包", ResourceTypes.Mod => "Mod ", ResourceTypes.ResourcePack => "资源包", ResourceTypes.Shader => "光影包", ResourceTypes.DataPack => "数据包", ResourceTypes.Map => "地图", _ => null };
                string? defaultFolder = null, mapSaves = null;
                if (file.ResourceType != ResourceTypes.ModPack) {
                    string? subFolder = file.ResourceType switch { ResourceTypes.Mod => "mods\\", ResourceTypes.ResourcePack => "resourcepacks\\", ResourceTypes.Shader => "shaderpacks\\", ResourceTypes.DataPack => "", ResourceTypes.Map => "saves\\", _ => null };
                    ModLoaders allowed = file.ModLoaders != ModLoaders.None ? file.ModLoaders : Project.ModLoaders != ModLoaders.None ? Project.ModLoaders : ModLoaders.None;
                    string? lastFolder = file.ResourceType == ResourceTypes.Map ? null : download.CachedFolders.Get(file.ResourceType);
                    Logger.Info(description + "要求的加载器种类：" + allowed);
                    if (file.ResourceType == ResourceTypes.Mod) {
                        defaultFolder = ChooseModDownloadFolder(DownloadTargetInstance, download.SelectedInstance(), lastFolder, instance => InstanceSuitable(file, instance, allowed));
                        if (defaultFolder is not null) DirectoryUtils.Create(defaultFolder);
                    }
                    if (defaultFolder is not null) Logger.Info("使用目标版本的 Mod 文件夹：" + defaultFolder);
                    else if (lastFolder is not null) {
                        defaultFolder = lastFolder; Logger.Info("使用上次下载时的文件夹作为默认下载位置：" + defaultFolder);
                    } else if (download.SelectedInstance() is not null && InstanceSuitable(file, download.SelectedInstance()!, allowed)) {
                        defaultFolder = download.SelectedInstance()!.PathIndie + subFolder; DirectoryUtils.Create(defaultFolder); Logger.Info("使用当前版本作为默认下载位置：" + defaultFolder);
                    } else {
                        bool needLoad = !download.InstanceListFinished();
                        if (needLoad) { download.Hint("正在查找适合的游戏版本……", 0); download.LoadInstanceList(); }
                        IEnumerable<DirectoryInfo> suitable = download.Instances().Where(instance => InstanceSuitable(file, instance, allowed)).Select(instance => DirectoryUtils.GetInfo(instance.PathIndie + subFolder));
                        if (suitable.Any()) {
                            DirectoryInfo selected = suitable.OrderByDescending(folder => folder.Exists ? folder.LastWriteTimeUtc : DateTime.MinValue).ThenByDescending(folder => folder.Exists ? folder.GetFiles().Length : -1).First();
                            defaultFolder = PathUtils.RemoveExtendedPrefix(selected.FullName); DirectoryUtils.Create(defaultFolder); Logger.Info("使用适合的游戏版本作为默认下载位置：" + defaultFolder);
                        } else {
                            defaultFolder = download.MinecraftFolder(); if (file.ResourceType == ResourceTypes.Map) defaultFolder = Path.Combine(defaultFolder, "saves");
                            if (needLoad) download.Hint("当前 MC 文件夹中没有找到合适的版本！", 0); else Logger.Info("由于当前版本不兼容，使用当前的 MC 文件夹作为默认下载位置");
                        }
                    }
                }
                if (file.ResourceType == ResourceTypes.Map) { mapSaves = defaultFolder; defaultFolder = download.MapDownloadFolder(mapSaves!); }
                string? fileName;
                if (Same(Project.TranslatedName, Project.RawName)) fileName = file.FileName;
                else {
                    string chinese = SafeDisplay(Project.TranslatedName!.BeforeFirst(" (").BeforeFirst(" - "));
                    fileName = download.TranslateSetting() switch { 0 => "【" + chinese + "】" + file.FileName, 1 => "[" + chinese + "] " + file.FileName, 2 => chinese + "-" + file.FileName, 3 => file.FileName + "-" + chinese, _ => file.FileName };
                }
                if (file.ResourceType == ResourceTypes.Mod) fileName = fileName!.Replace("~", "-");
                download.RunInUi(() => {
                    string extension = file.ResourceType == ResourceTypes.Mod ? PathUtils.GetExtension(file.FileName!) == "litemod" ? "litemod" : "jar" : PathUtils.GetExtension(file.FileName!) == "mrpack" ? "mrpack" : "zip";
                    string? target = download.SaveFile(fileName, defaultFolder, extension, description + "文件");
                    if (target is null) return;
                    if (!ConfirmResourceCompatibility(file, target, mapSaves)) return;
                    if (file.ResourceType == ResourceTypes.Mod && download.InstallMod is not null) {
                        download.CachedFolders.Remember(ResourceTypes.Mod, PathUtils.RemoveLastPart(target));
                        download.InstallMod(Project,file,target,TargetResourceType == ResourceTypes.Any ? ResourceDownloadReason.Dependency : ResourceDownloadReason.Standalone,DownloadTargetInstance);
                        return;
                    }
                    string name = description + "下载：" + PathUtils.GetFileNameWithoutExtension(target) + " ";
                    if (file.ResourceType != ResourceTypes.Map && !PathUtils.IsSame(PathUtils.RemoveLastPart(target), defaultFolder)) download.CachedFolders.Remember(file.ResourceType, PathUtils.RemoveLastPart(target));
                    List<TLoader> loaders = new() { download.Loaders.Download("下载文件", new() { download.NetFile(file, target, TargetResourceType == ResourceTypes.Any ? ResourceDownloadReason.Dependency : ResourceDownloadReason.Standalone, null, ModLoaders.None) }, new MinecraftDownloadLoaderSettings { ProgressWeight = 6, Block = true }) };
                    if (file.ResourceType == ResourceTypes.Map) loaders.Add(CreateMapInstallLoader(download, target, mapSaves!));
                    TLoader loader = download.Loaders.Combo<int>(name, loaders, new MinecraftDownloadLoaderSettings());
                    download.Loaders.OnStateChanged(loader, current => { download.StateHint(current); if (download.Loaders.State(current) == download.States.Finished && file.ResourceType == ResourceTypes.ModPack) download.Explorer(target); });
                    download.Loaders.Start(loader, 1); download.Loaders.AddTaskbar<int>(loader); download.RefreshDownload(); download.RibbleDownload();
                });
            } catch (Exception error) { Logger.Error(error, "保存资源文件失败"); }
        }, "Download Resource Detail Save");
    }

    private bool ConfirmResourceCompatibility(TVersion file, string target, string? saves) {
        if (download.ConfirmCompatibility is not { } confirm ||
            file.ResourceType is not (ResourceTypes.ResourcePack or ResourceTypes.Shader or ResourceTypes.DataPack or ResourceTypes.Map))
            return true;
        var versions = file.ExactGameVersions ?? file.GameVersions;
        if (versions.Count == 0 || !versions.Any(McVersion.IsStandardFormat)) return true;
        string folder = Path.GetDirectoryName(Path.GetFullPath(target))!;
        string? worldSaves = null;
        if (file.ResourceType == ResourceTypes.DataPack &&
            string.Equals(Path.GetFileName(folder), "datapacks", StringComparison.OrdinalIgnoreCase))
            worldSaves = Directory.GetParent(folder)?.Parent?.FullName;
        var owner = new[] { DownloadTargetInstance, download.SelectedInstance() }.OfType<TInstance>()
            .Concat(download.Instances()).Distinct().FirstOrDefault(instance => file.ResourceType switch {
                ResourceTypes.ResourcePack => PathUtils.IsSame(folder, Path.Combine(instance.PathIndie, "resourcepacks")),
                ResourceTypes.Shader => PathUtils.IsSame(folder, Path.Combine(instance.PathIndie, "shaderpacks")),
                ResourceTypes.DataPack => worldSaves is not null && PathUtils.IsSame(worldSaves, Path.Combine(instance.PathIndie, "saves")),
                ResourceTypes.Map => saves is not null && PathUtils.IsSame(saves, Path.Combine(instance.PathIndie, "saves")),
                _ => false
            });
        if (owner is null) return true;
        if (!owner.IsLoaded) owner.Load();
        string game = owner.Version.VanillaName;
        return !owner.Version.Reliable || !McVersion.IsStandardFormat(game) || versions.Contains(game, StringComparer.OrdinalIgnoreCase) ||
            confirm($"下载源未标注此文件支持目标实例的 Minecraft {game}。是否继续下载？");
    }

    public static TLoader CreateMapInstallLoader(ResourceDetailDownloadHost<TLoader, TNetFile, TVersion, TInstance> download, string target, string savesFolder) {
        TLoader loader = download.Loaders.NewTask<int, string>("解压安装地图存档", task => {
            try { task.Output = download.InstallMap(target, savesFolder, task.Cancellation()); }
            catch (OperationCanceledException) { throw; }
            catch (Exception error) { throw new IOException("地图已下载，但自动解压安装失败，原 ZIP 已保留：" + target + "\r\n" + error.Message, error); }
        }, new MinecraftDownloadLoaderSettings { ProgressWeight = 2 });
        download.InterruptOnCancel(loader, false);
        download.Loaders.OnStateChanged(loader, current => {
            if (download.Loaders.State(current) != download.States.Finished) return;
            download.Hint("地图已解压安装：" + Path.GetFileName(download.Loaders.WrapTask<int, string>(loader).Output), 2); download.RefreshCurrentResources();
        });
        return loader;
    }
}
