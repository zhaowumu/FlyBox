using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Forms = System.Windows.Forms;
using Point = System.Drawing.Point;

namespace FlyBox;

public partial class CompanionCard : Window
{
    readonly App app;
    readonly Random rng = new();
    CompanionState state;
    List<(string Path, string Creator)> pool = [];
    string scannedFolder = "";
    (string Path, string Creator)? currentPick;
    CharacterProfile? editingChar;
    string pendingAvatarPath = "";
    int galleryIndex;
    bool switchingChar;
    Point anchor;

    internal CompanionCard(App owner)
    {
        app = owner;
        state = CompanionStore.Load(app.Root);
        InitializeComponent();
        EditPersona.ItemsSource = CompanionStore.Personas;
        PreviewKeyDown += (_, e) =>
        {
            if (e.Key == Key.Escape) { Hide(); e.Handled = true; return; }
            if (ExploreView.Visibility == Visibility.Visible && Keyboard.FocusedElement is not TextBox)
            {
                if (e.Key is Key.Space or Key.Right) { e.Handled = true; NextRandom(this, e); }
                else if (e.Key == Key.Delete) { e.Handled = true; TrashCurrent(this, e); }
            }
        };
        BuildStars();
        SelectMode(state.Characters.Count > 0 ? "raise" : "explore");
    }

    internal CharacterProfile? PetCharacter =>
        string.IsNullOrEmpty(state.PetCharacterId)
            ? null
            : state.Characters.FirstOrDefault(c => c.Id == state.PetCharacterId);

    internal async void Toggle(Point petAnchor)
    {
        if (IsVisible) { Hide(); return; }
        anchor = petAnchor;
        Show();
        Place();
        Activate();
        Desktop.SetForegroundWindow(this.Handle());
        await EnsurePoolAsync();
        if (ExploreView.Visibility == Visibility.Visible && currentPick == null)
            ShowRandomImage();
        if (RaiseView.Visibility == Visibility.Visible)
            RefreshRaiseView();
    }

    void Place()
    {
        UpdateLayout();
        var area = Forms.Screen.FromPoint(anchor).WorkingArea;
        var box = this.Bounds();
        int x = anchor.X - box.Width - 10;
        if (x < area.Left + 8) x = anchor.X + 60;
        int y = anchor.Y - box.Height + 60;
        this.MoveTo(Desktop.Clamp(new Point(x, y), area, box.Width, box.Height));
    }

    void DragCard(object sender, MouseButtonEventArgs e)
    {
        if (e.LeftButton == MouseButtonState.Pressed) DragMove();
    }

    void HideCard(object sender, RoutedEventArgs e) => Hide();
    void OpenCivitaiSettings(object sender, RoutedEventArgs e) { Hide(); app.ShowCivitai(); }
    void GoExplore(object sender, RoutedEventArgs e) => SelectMode("explore");

    void SwitchTab(object sender, RoutedEventArgs e)
        => SelectMode(sender == ExploreTabBtn ? "explore" : "raise");

    void SelectMode(string mode)
    {
        ExploreView.Visibility = mode == "explore" ? Visibility.Visible : Visibility.Collapsed;
        RaiseView.Visibility = mode == "raise" ? Visibility.Visible : Visibility.Collapsed;
        EditorView.Visibility = mode == "editor" ? Visibility.Visible : Visibility.Collapsed;

        StyleTab(ExploreTabBtn, mode == "explore");
        StyleTab(RaiseTabBtn, mode == "raise");
        CardStatus.Visibility = Visibility.Collapsed;

        if (mode == "explore")
        {
            _ = EnsurePoolAndPickAsync();
            UpdateExploreActions();
        }
        else if (mode == "raise")
        {
            RefreshRaiseView();
        }
    }

    void StyleTab(Button btn, bool active)
    {
        btn.SetResourceReference(BackgroundProperty, active ? "PrimaryBrush" : "SoftBrush");
        if (active) btn.Foreground = Brushes.White;
        else btn.SetResourceReference(ForegroundProperty, "SecondaryBrush");
    }

    async Task EnsurePoolAndPickAsync()
    {
        await EnsurePoolAsync();
        if (currentPick == null) ShowRandomImage();
    }

    async Task EnsurePoolAsync()
    {
        string folder = app.Settings.Civitai.DataFolder;
        if (string.IsNullOrWhiteSpace(folder) && Directory.Exists(@"E:\Soft\CivitaiSyncTool\CivitaiImageData"))
        {
            folder = @"E:\Soft\CivitaiSyncTool\CivitaiImageData";
            app.Settings.Civitai.DataFolder = folder;
            app.Save();
        }
        if (string.Equals(folder, scannedFolder, StringComparison.OrdinalIgnoreCase) && pool.Count > 0) return;
        scannedFolder = folder;
        pool = await Task.Run(() =>
        {
            if (!string.IsNullOrWhiteSpace(folder) && File.Exists(Path.Combine(folder, "flybox.db")))
            {
                try
                {
                    var db = new CivitaiDb(folder);
                    var fromDb = db.GetRandomImagePool();
                    if (fromDb.Count > 0) return fromDb;
                }
                catch { }
            }
            return CompanionStore.ScanImages(folder);
        });
        PoolPillText.Text = $"图库 {pool.Count} 张";
        PoolPill.Visibility = pool.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    void ShowRandomImage()
    {
        if (pool.Count == 0)
        {
            ExploreImage.Source = null;
            ExploreEmpty.Visibility = Visibility.Visible;
            CreatorPill.Visibility = Visibility.Collapsed;
            currentPick = null;
            UpdateExploreActions();
            return;
        }
        ExploreEmpty.Visibility = Visibility.Collapsed;
        var pick = pool[rng.Next(pool.Count)];
        currentPick = pick;
        ExploreImage.Source = LoadBitmap(pick.Path, 760);
        CreatorPillText.Text = "@" + pick.Creator;
        CreatorPill.Visibility = Visibility.Visible;
        RefreshImageMetaUI();
        UpdateExploreActions();
    }

    void UpdateExploreActions()
    {
        bool hasImg = currentPick != null;
        TrashBtn.IsEnabled = PinBtn.IsEnabled = CreateCharBtn.IsEnabled = hasImg;
        AddToGalleryBtn.Visibility = hasImg && state.Characters.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    CompanionImageMeta GetOrCreateMeta(string path, string creator)
    {
        if (!state.Images.TryGetValue(path, out var meta))
            state.Images[path] = meta = new CompanionImageMeta { Path = path, Creator = creator };
        return meta;
    }

    void BuildStars()
    {
        StarsPanel.Children.Clear();
        for (int i = 1; i <= 5; i++)
        {
            int score = i;
            var btn = new Button
            {
                Content = "☆",
                Tag = score,
                Background = Brushes.Transparent,
                Padding = new Thickness(3, 1, 3, 1),
                FontSize = 17
            };
            btn.Click += (_, _) =>
            {
                if (currentPick is not { } pick) return;
                var meta = GetOrCreateMeta(pick.Path, pick.Creator);
                meta.Rating = meta.Rating == score ? 0 : score;
                CompanionStore.Save(app.Root, state);
                RefreshImageMetaUI();
            };
            StarsPanel.Children.Add(btn);
        }
    }

    void RefreshImageMetaUI()
    {
        int rating = 0;
        List<string> tags = [];
        if (currentPick is { } pick && state.Images.TryGetValue(pick.Path, out var meta))
        {
            rating = meta.Rating;
            tags = meta.Tags;
        }
        foreach (Button btn in StarsPanel.Children)
        {
            int idx = (int)btn.Tag;
            btn.Content = idx <= rating ? "★" : "☆";
            if (idx <= rating) btn.Foreground = new SolidColorBrush(Color.FromRgb(250, 173, 20));
            else btn.SetResourceReference(ForegroundProperty, "MutedBrush");
        }
        TagChips.Children.Clear();
        foreach (var tag in tags)
        {
            string t = tag;
            var chip = new Button
            {
                Content = $"#{t} ×",
                Padding = new Thickness(8, 3, 8, 3),
                Margin = new Thickness(0, 0, 5, 5),
                FontSize = 11
            };
            chip.Click += (_, _) =>
            {
                if (currentPick is not { } p) return;
                if (state.Images.TryGetValue(p.Path, out var m))
                {
                    m.Tags.Remove(t);
                    CompanionStore.Save(app.Root, state);
                    RefreshImageMetaUI();
                }
            };
            TagChips.Children.Add(chip);
        }
    }

    void TagInputKey(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter) { e.Handled = true; AddTag(sender, e); }
    }

    void AddTag(object sender, RoutedEventArgs e)
    {
        if (currentPick is not { } pick) return;
        string raw = TagInput.Text.Trim();
        if (raw.Length == 0) return;
        var meta = GetOrCreateMeta(pick.Path, pick.Creator);
        foreach (var part in raw.Split([',', '，', ' '], StringSplitOptions.RemoveEmptyEntries))
        {
            if (!meta.Tags.Contains(part, StringComparer.OrdinalIgnoreCase))
                meta.Tags.Add(part);
        }
        TagInput.Clear();
        CompanionStore.Save(app.Root, state);
        RefreshImageMetaUI();
    }

    async void NextRandom(object sender, RoutedEventArgs e)
    {
        await EnsurePoolAsync();
        ShowRandomImage();
    }

    void TrashCurrent(object sender, RoutedEventArgs e)
    {
        if (currentPick is not { } pick) return;
        bool inUse = state.Characters.Any(c =>
            string.Equals(c.AvatarPath, pick.Path, StringComparison.OrdinalIgnoreCase) ||
            c.Gallery.Any(g => string.Equals(g, pick.Path, StringComparison.OrdinalIgnoreCase)));
        if (inUse)
        {
            ShowTip("这张图已绑定为角色立绘，已保护跳过删除。");
            return;
        }
        try
        {
            ExploreImage.Source = null;
            if (File.Exists(pick.Path))
            {
                Microsoft.VisualBasic.FileIO.FileSystem.DeleteFile(
                    pick.Path,
                    Microsoft.VisualBasic.FileIO.UIOption.OnlyErrorDialogs,
                    Microsoft.VisualBasic.FileIO.RecycleOption.SendToRecycleBin);
            }
            if (!string.IsNullOrWhiteSpace(scannedFolder) && Directory.Exists(scannedFolder))
            {
                try { new CivitaiDb(scannedFolder).MarkIgnoredByPath(pick.Path); }
                catch { }
            }
            state.Images.Remove(pick.Path);
            CompanionStore.Save(app.Root, state);
            pool.RemoveAll(p => string.Equals(p.Path, pick.Path, StringComparison.OrdinalIgnoreCase));
            PoolPillText.Text = $"图库 {pool.Count} 张";
            ShowRandomImage();
            ShowTip("已移入回收站并标记忽略（同步不会再重下）。");
        }
        catch { ShowTip("移入回收站失败，请检查文件是否被占用。"); }
    }

    void PinCurrent(object sender, RoutedEventArgs e)
    {
        if (currentPick is not { } pick || !File.Exists(pick.Path)) return;
        try
        {
            using var raw = new System.Drawing.Bitmap(pick.Path);
            int maxDim = 480;
            double ratio = Math.Min(1.0, (double)maxDim / Math.Max(raw.Width, raw.Height));
            int w = Math.Max(80, (int)(raw.Width * ratio));
            int h = Math.Max(80, (int)(raw.Height * ratio));
            using var resized = new System.Drawing.Bitmap(raw, w, h);
            var area = Forms.Screen.FromPoint(anchor).WorkingArea;
            var pos = new Point(area.Left + (area.Width - w) / 2, area.Top + (area.Height - h) / 2);
            new PinWindow(resized, pos).Show();
            ShowTip("已弹出到桌面（可拖动、滚轮缩放、双击关闭）。");
        }
        catch { ShowTip("无法弹出该图片。"); }
    }

    void AddImageToActiveCharacter(object sender, RoutedEventArgs e)
    {
        if (currentPick is not { } pick) return;
        var active = ActiveCharacter();
        if (active == null) return;
        if (!active.Gallery.Contains(pick.Path, StringComparer.OrdinalIgnoreCase))
        {
            active.Gallery.Add(pick.Path);
            var meta = GetOrCreateMeta(pick.Path, pick.Creator);
            meta.CharacterId = active.Id;
            CompanionStore.Save(app.Root, state);
            ShowTip($"已追加到「{active.Name}」的立绘相册（共 {active.Gallery.Count} 张）。");
        }
        else ShowTip($"这张图已在「{active.Name}」相册中。");
    }

    void StartCreateCharacter(object sender, RoutedEventArgs e)
    {
        if (currentPick is not { } pick) return;
        editingChar = null;
        pendingAvatarPath = pick.Path;
        EditorTitle.Text = "创建新角色";
        EditorAvatar.Source = LoadBitmap(pick.Path, 200);
        EditName.Text = pick.Creator;
        EditNickname.Text = "主人";
        EditPersona.SelectedIndex = 0;
        var tags = state.Images.TryGetValue(pick.Path, out var meta) ? meta.Tags : [];
        EditTags.Text = string.Join("，", tags);
        EditBio.Text = "";
        DeleteCharBtn.Visibility = Visibility.Collapsed;
        SelectMode("editor");
        EditName.Focus();
        EditName.SelectAll();
    }

    void EditCurrentCharacter(object sender, RoutedEventArgs e)
    {
        var c = ActiveCharacter();
        if (c == null) return;
        editingChar = c;
        pendingAvatarPath = c.AvatarPath;
        EditorTitle.Text = "编辑角色档案";
        EditorAvatar.Source = LoadBitmap(c.AvatarPath, 200);
        EditName.Text = c.Name;
        EditNickname.Text = c.Nickname;
        EditPersona.SelectedItem = CompanionStore.Personas.Contains(c.Persona) ? c.Persona : CompanionStore.Personas[0];
        EditTags.Text = string.Join("，", c.Tags);
        EditBio.Text = c.Bio;
        DeleteCharBtn.Visibility = Visibility.Visible;
        SelectMode("editor");
    }

    void CancelEditor(object sender, RoutedEventArgs e)
        => SelectMode(editingChar != null ? "raise" : "explore");

    void SaveCharacter(object sender, RoutedEventArgs e)
    {
        string name = EditName.Text.Trim();
        if (name.Length == 0) { ShowTip("请填写角色名称。"); return; }
        var tags = EditTags.Text.Split([',', '，', ' '], StringSplitOptions.RemoveEmptyEntries).Distinct().ToList();
        string persona = EditPersona.SelectedItem as string ?? "温柔";
        string nick = string.IsNullOrWhiteSpace(EditNickname.Text) ? "主人" : EditNickname.Text.Trim();

        if (editingChar == null)
        {
            var created = new CharacterProfile
            {
                Name = name,
                Nickname = nick,
                Persona = persona,
                Bio = EditBio.Text.Trim(),
                Tags = tags,
                AvatarPath = pendingAvatarPath,
                Gallery = string.IsNullOrEmpty(pendingAvatarPath) ? [] : [pendingAvatarPath]
            };
            created.Logs.Add($"{DateTime.Now:MM-dd HH:mm}  [初遇]  {name} 加入了你的桌面。");
            state.Characters.Add(created);
            state.ActiveCharacterId = created.Id;
            if (currentPick is { } pick)
            {
                var meta = GetOrCreateMeta(pick.Path, pick.Creator);
                meta.CharacterId = created.Id;
            }
        }
        else
        {
            editingChar.Name = name;
            editingChar.Nickname = nick;
            editingChar.Persona = persona;
            editingChar.Bio = EditBio.Text.Trim();
            editingChar.Tags = tags;
        }
        CompanionStore.Save(app.Root, state);
        app.SyncPetAvatar();
        editingChar = null;
        galleryIndex = 0;
        SelectMode("raise");
    }

    void DeleteCharacter(object sender, RoutedEventArgs e)
    {
        if (editingChar == null) return;
        state.Characters.Remove(editingChar);
        if (state.ActiveCharacterId == editingChar.Id)
            state.ActiveCharacterId = state.Characters.FirstOrDefault()?.Id;
        if (state.PetCharacterId == editingChar.Id)
            state.PetCharacterId = null;
        CompanionStore.Save(app.Root, state);
        app.SyncPetAvatar();
        editingChar = null;
        SelectMode("raise");
    }

    CharacterProfile? ActiveCharacter()
    {
        if (state.Characters.Count == 0) return null;
        var found = state.Characters.FirstOrDefault(c => c.Id == state.ActiveCharacterId) ?? state.Characters[0];
        state.ActiveCharacterId = found.Id;
        return found;
    }

    void RefreshRaiseView(string? reply = null, string? delta = null)
    {
        var active = ActiveCharacter();
        NoCharState.Visibility = active == null ? Visibility.Visible : Visibility.Collapsed;
        CharContent.Visibility = active != null ? Visibility.Visible : Visibility.Collapsed;
        if (active == null) return;

        CompanionStore.RecoverEnergy(active);
        switchingChar = true;
        CharPicker.ItemsSource = state.Characters.Select(c => $"{c.Name}  ·  {c.StageName}").ToList();
        CharPicker.SelectedIndex = state.Characters.IndexOf(active);
        switchingChar = false;

        var imgs = active.Gallery.Where(File.Exists).ToList();
        if (imgs.Count == 0 && File.Exists(active.AvatarPath)) imgs.Add(active.AvatarPath);
        galleryIndex = imgs.Count > 0 ? ((galleryIndex % imgs.Count) + imgs.Count) % imgs.Count : 0;
        CharImage.Source = imgs.Count > 0 ? LoadBitmap(imgs[galleryIndex], 700) : null;
        GalleryNav.Visibility = imgs.Count > 1 ? Visibility.Visible : Visibility.Collapsed;

        CharBadge.Text = $"{active.StageName}  ·  {active.Persona}" + (imgs.Count > 1 ? $"  ·  {galleryIndex + 1}/{imgs.Count}" : "");
        bool isPet = state.PetCharacterId == active.Id;
        SetPetBtn.Content = isPet ? "换回狐狸" : "设为桌宠";

        SpeechText.Text = reply ?? $"「{active.Nickname}，我在呢。今天想一起做什么？」";
        DeltaText.Text = delta ?? "";
        DeltaText.Visibility = string.IsNullOrEmpty(delta) ? Visibility.Collapsed : Visibility.Visible;

        AffBar.Value = Math.Min(400, active.Affection);
        AffVal.Text = $"{active.Affection}";
        MoodBar.Value = active.Mood;
        MoodVal.Text = $"{active.Mood}/100";
        EnergyBar.Value = active.Energy;
        EnergyVal.Text = $"{active.Energy}/100";
        TrustBar.Value = active.Trust;
        TrustVal.Text = $"{active.Trust}/100";

        RecentLogs.Text = active.Logs.Count > 0
            ? string.Join("\n", active.Logs.Take(3))
            : "还没有互动记录，点上方按钮开始互动吧。";
    }

    void CharSelected(object sender, SelectionChangedEventArgs e)
    {
        if (switchingChar || CharPicker.SelectedIndex < 0 || CharPicker.SelectedIndex >= state.Characters.Count) return;
        state.ActiveCharacterId = state.Characters[CharPicker.SelectedIndex].Id;
        galleryIndex = 0;
        CompanionStore.Save(app.Root, state);
        RefreshRaiseView();
    }

    void PrevPortrait(object sender, RoutedEventArgs e) { galleryIndex--; RefreshRaiseView(); }
    void NextPortrait(object sender, RoutedEventArgs e) { galleryIndex++; RefreshRaiseView(); }

    void TogglePetAvatar(object sender, RoutedEventArgs e)
    {
        var active = ActiveCharacter();
        if (active == null) return;
        state.PetCharacterId = state.PetCharacterId == active.Id ? null : active.Id;
        CompanionStore.Save(app.Root, state);
        app.SyncPetAvatar();
        RefreshRaiseView(state.PetCharacterId == active.Id
            ? $"「好呀{active.Nickname}，现在我就在桌面陪着你啦！」"
            : "已切换回小狐狸桌宠。");
    }

    void DoInteract(object sender, RoutedEventArgs e)
    {
        var active = ActiveCharacter();
        if (active == null || ((Button)sender).Tag is not string action) return;
        var (reply, delta) = CompanionStore.Interact(active, action);
        CompanionStore.Save(app.Root, state);
        RefreshRaiseView(reply, delta);
    }

    void ShowTip(string msg)
    {
        CardStatus.Text = msg;
        CardStatus.Visibility = Visibility.Visible;
    }

    static BitmapImage? LoadBitmap(string path, int decodeWidth)
    {
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path)) return null;
        try
        {
            var bmp = new BitmapImage();
            bmp.BeginInit();
            bmp.CacheOption = BitmapCacheOption.OnLoad;
            bmp.DecodePixelWidth = decodeWidth;
            bmp.UriSource = new Uri(path);
            bmp.EndInit();
            bmp.Freeze();
            return bmp;
        }
        catch { return null; }
    }
}
