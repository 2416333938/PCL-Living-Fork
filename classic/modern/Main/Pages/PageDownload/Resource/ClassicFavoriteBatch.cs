// SPDX-License-Identifier: MPL-2.0
#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using MeloongCore;
using PCLCS;
using Instance = PCL.ModMinecraft.McInstance;

namespace PCL;

/// <summary>Classic dialog content whose width and confirm button follow the content (see MessageDialogPlatform).</summary>
internal interface IClassicDialogBody {
    double PreferredWidth { get; }
    bool CanConfirm { get; }
    event EventHandler? ConfirmationChanged;
}

/// <summary>
/// The classic frontend's batch download of favorites, in the original dialog style: first pick the instance, then
/// check compatibility for it, then confirm. Matching and downloading are shared with the workbench (FavoriteModBatch).
/// </summary>
internal static class ClassicFavoriteBatch {
    internal static string Spaced(string kind) => kind == "Mod" ? " Mod" : kind;

    internal static async Task RunAsync(IReadOnlyList<ResourceFavorite> favorites, ResourceTypes type) {
        string kind = Spaced(FavoriteModBatch.KindName(type));
        var entries = FavoriteModBatch.Selected(favorites, type);
        if (entries.Length == 0) return;
        try {
            var (candidates, counts) = await Task.Run(() => {
                var found = FavoriteModBatch.Candidates(type);
                IReadOnlyDictionary<Instance, int>? mods = type == ResourceTypes.Mod ? found.ToDictionary(instance => instance, CountMods) : null;
                return (found, mods);
            });
            if (candidates.Length == 0) {
                ModMain.Hint(type == ResourceTypes.Mod ? "当前游戏文件夹里没有装了模组加载器的实例。" : "当前游戏文件夹里没有可用的实例。", ModMain.HintType.Red);
                return;
            }
            if (type == ResourceTypes.Mod && !ModModpackMode.ConfirmModAction("批量安装收藏 Mod")) return;
            Instance? target = ModMinecraft.McInstanceSelected;
            string? world = null;
            while (true) {
                // Step 1: where to install. Nothing is checked until this is confirmed.
                ClassicFavoriteTargetView? pick = null;
                if (ModMain.MyMsgBoxConfirmContent("", "选择安装" + kind + "的实例", "开始检测",
                        () => pick = new ClassicFavoriteTargetView(type, candidates, counts, target, world), "取消", IsWarn: false) != 1 ||
                    pick?.Selected is not { } chosen) return;
                target = chosen;
                world = pick.World;
                // Step 2: match versions and prerequisites for that instance; "上一步" returns to step 1.
                ClassicFavoriteCheckView? check = null;
                int result = ModMain.MyMsgBoxConfirmContent("", "批量下载收藏的" + kind, "下载并安装",
                    () => check = new ClassicFavoriteCheckView(entries, type, chosen, world), "取消", "上一步", IsWarn: false);
                check?.Stop();
                if (result == 3) continue;
                if (result != 1 || check?.Preview is not { CanStart: true } preview) return;
                FavoriteModBatch.Start(preview);
                ModMain.Hint($"已开始下载 {preview.Count} 个{kind}" + (preview.DependencyCount > 0 ? $"和 {preview.DependencyCount} 个前置" : "") +
                    $"到 {preview.Target.Name}。", ModMain.HintType.Green);
                return;
            }
        } catch (Exception error) {
            Logger.Warn(error, "无法开始批量下载收藏" + kind);
            ModMain.MyMsgBox(error.Message, "批量下载收藏", "确定", IsWarn: true);
        }
    }

    private static int CountMods(Instance instance) {
        try {
            string mods = Path.Combine(instance.PathIndie, "mods");
            return Directory.Exists(mods) ? Directory.EnumerateFiles(mods, "*.jar").Count() : 0;
        } catch (Exception) { return -1; }
    }

    internal static string Environment(Instance instance) {
        var loaders = instance.Version.ModLoaderVersions
            .Select(pair => pair.Value is { Length: > 0 } version && version != "未知版本" ? $"{pair.Key} {version}" : pair.Key.ToString()).ToArray();
        return instance.Version.VanillaName + " · " + (loaders.Length == 0 ? "原版" : string.Join(" · ", loaders));
    }

    internal static TextBlock Label(string text, string brush = "ColorBrushGray3", double top = 0, double bottom = 0) {
        var label = new TextBlock { Text = text, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, top, 0, bottom) };
        label.SetResourceReference(TextBlock.ForegroundProperty, brush);
        return label;
    }
}

/// <summary>Step 1: the instances of the current game folder as original list items, the selected instance checked.</summary>
internal sealed class ClassicFavoriteTargetView : StackPanel, IClassicDialogBody {
    private readonly ResourceTypes _type;
    private readonly MyComboBox? _worlds;
    private string[] _worldPaths = [];
    private string? _initialWorld;
    public double PreferredWidth => 560;
    public bool CanConfirm => Selected is not null && (_worlds is null || World is not null);
    public event EventHandler? ConfirmationChanged;
    internal Instance? Selected { get; private set; }
    internal string? World => _worlds is { SelectedIndex: >= 0 } worlds && worlds.SelectedIndex < _worldPaths.Length ? _worldPaths[worlds.SelectedIndex] : null;

    internal ClassicFavoriteTargetView(ResourceTypes type, Instance[] candidates, IReadOnlyDictionary<Instance, int>? modCounts, Instance? preferred, string? world) {
        _type = type;
        _initialWorld = world;
        Width = PreferredWidth - 60;
        Children.Add(ClassicFavoriteBatch.Label(type == ResourceTypes.Mod
            ? "只列出当前游戏文件夹中装有模组加载器的实例。确认后会挑选合适的版本，并检查必需前置和已启用的 Mod。"
            : type == ResourceTypes.DataPack ? "数据包不需要模组加载器，装在存档里：选好实例后再选一个存档。确认后会按游戏版本挑选文件。"
            : ClassicFavoriteBatch.Spaced(FavoriteModBatch.KindName(type)).Trim() + "不需要模组加载器，当前游戏文件夹里的实例都可以选。确认后会按它的游戏版本挑选合适的文件。",
            bottom: 10));
        var list = new StackPanel();
        Instance initial = candidates.FirstOrDefault(instance => instance == preferred) ?? candidates[0];
        foreach (var instance in candidates) {
            MyListItem item = instance.ToListItem().Init();
            item.Type = MyListItem.CheckType.RadioBox;
            string info = ClassicFavoriteBatch.Environment(instance);
            if (modCounts?.TryGetValue(instance, out int mods) == true && mods >= 0) info += mods == 0 ? " · 还没有 Mod" : $" · 已有 {mods} 个 Mod";
            if (instance == ModMinecraft.McInstanceSelected) info += " · 当前实例";
            item.Info = info;
            item.Checked = instance == initial;
            item.Check += (_, _) => Choose(instance);
            list.Children.Add(item);
        }
        Children.Add(new MyScrollViewer { Content = list, MaxHeight = 300, VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled });
        if (type == ResourceTypes.DataPack) {
            _worlds = new MyComboBox { Height = 30, Margin = new Thickness(0, 4, 0, 0) };
            _worlds.SelectionChanged += (_, _) => ConfirmationChanged?.Invoke(this, EventArgs.Empty);
            var row = new DockPanel { Margin = new Thickness(0, 12, 0, 0) };
            var label = ClassicFavoriteBatch.Label("安装到存档", "ColorBrush1", top: 4);
            label.Margin = new Thickness(0, 4, 12, 0);
            DockPanel.SetDock(label, Dock.Left);
            row.Children.Add(label);
            row.Children.Add(_worlds);
            Children.Add(row);
        }
        Choose(initial);
    }

    private void Choose(Instance instance) {
        Selected = instance;
        if (_worlds is { } worlds) {
            _worldPaths = FavoriteModBatch.Worlds(instance);
            worlds.Items.Clear();
            if (_worldPaths.Length == 0) worlds.Items.Add(new MyComboBoxItem { Content = "这个实例还没有存档" });
            foreach (string path in _worldPaths) worlds.Items.Add(new MyComboBoxItem { Content = Path.GetFileName(path) });
            worlds.IsEnabled = _worldPaths.Length > 0;
            int previous = _initialWorld is null ? -1 : Array.FindIndex(_worldPaths, path => string.Equals(path, _initialWorld, StringComparison.OrdinalIgnoreCase));
            _initialWorld = null;
            worlds.SelectedIndex = _worldPaths.Length == 0 ? -1 : Math.Max(0, previous);
        }
        ConfirmationChanged?.Invoke(this, EventArgs.Empty);
    }
}

/// <summary>Step 2: checks the chosen instance and lists what will be installed, added as prerequisites or skipped.</summary>
internal sealed class ClassicFavoriteCheckView : StackPanel, IClassicDialogBody {
    private readonly ResourceFavorite[] _entries;
    private readonly string _kind;
    private readonly ContentControl _body = new() { Focusable = false };
    private readonly TextBlock _progress = ClassicFavoriteBatch.Label("正在读取下载源……", top: 6);
    private CancellationTokenSource? _work;
    private bool _stopped;
    public double PreferredWidth => 600;
    public bool CanConfirm => Preview is { CanStart: true };
    public event EventHandler? ConfirmationChanged;
    internal FavoriteBatchPreview? Preview { get; private set; }

    internal ClassicFavoriteCheckView(ResourceFavorite[] entries, ResourceTypes type, Instance target, string? world) {
        _entries = entries;
        _kind = ClassicFavoriteBatch.Spaced(FavoriteModBatch.KindName(type));
        Width = PreferredWidth - 60;
        var header = ClassicFavoriteBatch.Label($"安装到 {target.Name}（{ClassicFavoriteBatch.Environment(target)}" +
            (world is null ? "" : " · 存档 " + Path.GetFileName(world)) + "）", "ColorBrush1", bottom: 10);
        Children.Add(header);
        Children.Add(_body);
        var loading = new MyLoading { Text = "正在检查兼容性", ShowProgress = false, AutoRun = false, HorizontalAlignment = HorizontalAlignment.Center,
            Margin = new Thickness(0, 14, 0, 0), State = new MyLoadingStateSimulator { LoadingState = MyLoading.MyLoadingState.Run } };
        _progress.HorizontalAlignment = HorizontalAlignment.Center;
        _progress.TextAlignment = TextAlignment.Center;
        _body.Content = new StackPanel { Margin = new Thickness(0, 0, 0, 14), Children = { loading, _progress } };
        Unloaded += (_, _) => Stop();

        var work = _work = new CancellationTokenSource();
        void Report(int done, string text) => Dispatcher.InvokeAsync(() => { if (!_stopped) _progress.Text = text; });
        Task.Run(() => FavoriteModBatch.Preview(entries, type, target, world, work.Token, Report), work.Token).ContinueWith(task => {
            if (_stopped || task.IsCanceled) return;
            if (task.Exception is { } error) ShowProblem(error.GetBaseException().Message);
            else {
                Preview = task.Result;
                Render(task.Result);
            }
            ConfirmationChanged?.Invoke(this, EventArgs.Empty);
        }, CancellationToken.None, TaskContinuationOptions.None, TaskScheduler.FromCurrentSynchronizationContext());
    }

    internal void Stop() {
        _stopped = true;
        _work?.Cancel();
        _work = null;
    }

    private void ShowProblem(string text) =>
        _body.Content = new StackPanel { Children = { ClassicFavoriteBatch.Label(text, "ColorBrushRedLight", bottom: 6),
            ClassicFavoriteBatch.Label("可以点「上一步」换一个实例，或稍后重试。") } };

    private void Render(FavoriteBatchPreview preview) {
        if (preview.Error is { } problem) { ShowProblem(problem); return; }
        int count = preview.Count, dependencies = preview.DependencyCount, skipped = preview.Skipped.Count;
        var panel = new StackPanel();
        string summary = count == 0 ? $"没有能装进 {preview.Target.Name} 的{_kind}，可以点「上一步」换一个实例。"
            : $"将安装 {count} 个{_kind}" + (dependencies > 0 ? $"，并补齐 {dependencies} 个前置" : "") +
              (preview.InstalledDependencies.Count > 0 ? $"，{preview.InstalledDependencies.Count} 个前置已安装" : "") +
              (skipped > 0 ? $"。将跳过 {skipped} 个项目。" : "。");
        panel.Children.Add(ClassicFavoriteBatch.Label(summary, count == 0 ? "ColorBrushRedLight" : "ColorBrush1", bottom: 10));
        if (preview.CompatibilityNote is { } note)
            panel.Children.Add(ClassicFavoriteBatch.Label(note, "ColorBrushRedLight", bottom: 10));
        var rows = new StackPanel();
        Section(rows, "有冲突，已跳过", preview.Skipped.Where(item => item.Conflict).Select(item =>
            ModDownloadDependencies.Card(item.Project, item.Project.TranslatedName, item.Reason, "冲突", true)));
        if (preview.Type == ResourceTypes.Mod) {
            Section(rows, "将安装", preview.Mods.Where(file => !file.Dependency).Select(file => Card(file.Project, file.Version, "将安装", false)));
            Section(rows, "补齐前置", preview.Mods.Where(file => file.Dependency).Select(file => Card(file.Project, file.Version, "补齐前置", false)));
            Section(rows, "已安装的前置", preview.InstalledDependencies.Select(item => ModDownloadDependencies.Card(item.Project!, item.Name,
                item.Version?.Display ?? item.Version?.FileName ?? "", "已安装", false)));
        } else Section(rows, "将下载", preview.Resources.Select(file => Card(file.Project, file.Version, "将下载", false)));
        Section(rows, "跳过", preview.Skipped.Where(item => !item.Conflict).Select(item =>
            ModDownloadDependencies.Card(item.Project, item.Project.TranslatedName, item.Reason, "跳过", true)));
        panel.Children.Add(new MyScrollViewer { Content = rows, MaxHeight = 320, VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled });
        _body.Content = panel;
    }

    private static Border Card(ResourceProjectModelData project, ResourceVersion version, string status, bool warning) =>
        ModDownloadDependencies.Card(project, project.TranslatedName,
            string.Join(" · ", new[] { version.Display, version.FileName }.Where(text => !string.IsNullOrWhiteSpace(text)).Distinct()), status, warning);

    private static void Section(Panel rows, string title, IEnumerable<Border> cards) {
        var items = cards.ToArray();
        if (items.Length == 0) return;
        var heading = ClassicFavoriteBatch.Label($"{title}（{items.Length}）", "ColorBrush1", top: rows.Children.Count > 0 ? 4 : 0, bottom: 8);
        heading.FontWeight = FontWeights.SemiBold;
        rows.Children.Add(heading);
        foreach (var card in items) rows.Children.Add(card);
    }
}
