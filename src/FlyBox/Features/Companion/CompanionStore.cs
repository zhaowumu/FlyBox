using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;

namespace FlyBox;

internal static class CompanionStore
{
    static readonly HashSet<string> ImageExts = new(StringComparer.OrdinalIgnoreCase)
        { ".jpg", ".jpeg", ".png", ".webp" };
    static readonly Random Rng = new();

    public static readonly string[] Personas = ["温柔", "傲娇", "高冷", "元气", "腹黑"];

    public static string StateFile(string root) => Path.Combine(root, "companion.json");

    public static CompanionState Load(string root)
    {
        try
        {
            string file = StateFile(root);
            if (!File.Exists(file)) return new();
            var state = JsonSerializer.Deserialize<CompanionState>(File.ReadAllText(file)) ?? new();
            state.Characters ??= [];
            state.Images ??= new(StringComparer.OrdinalIgnoreCase);
            return state;
        }
        catch { return new(); }
    }

    public static void Save(string root, CompanionState state)
    {
        try
        {
            Directory.CreateDirectory(root);
            string file = StateFile(root);
            string tmp = file + ".tmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(state, new JsonSerializerOptions { WriteIndented = true }));
            File.Move(tmp, file, true);
        }
        catch { }
    }

    public static List<(string Path, string Creator)> ScanImages(string dataFolder)
    {
        List<(string, string)> list = [];
        if (string.IsNullOrWhiteSpace(dataFolder) || !Directory.Exists(dataFolder)) return list;
        try
        {
            foreach (var creatorDir in Directory.EnumerateDirectories(dataFolder))
            {
                string creator = Path.GetFileName(creatorDir);
                if (string.IsNullOrWhiteSpace(creator)) continue;
                try
                {
                    foreach (var file in Directory.EnumerateFiles(creatorDir, "*", SearchOption.AllDirectories))
                    {
                        if (ImageExts.Contains(Path.GetExtension(file)))
                            list.Add((file, creator));
                    }
                }
                catch { }
            }
        }
        catch { }
        return list;
    }

    public static void RecoverEnergy(CharacterProfile c)
    {
        var elapsed = DateTime.UtcNow - c.LastActiveUtc;
        if (elapsed.TotalMinutes >= 10)
        {
            int recover = (int)(elapsed.TotalMinutes / 10) * 5;
            c.Energy = Math.Clamp(c.Energy + recover, 0, 100);
            c.LastActiveUtc = DateTime.UtcNow;
        }
    }

    public static (string Reply, string Delta) Interact(CharacterProfile c, string action)
    {
        RecoverEnergy(c);
        int oldLevel = c.Level;
        int dAff = 0, dMood = 0, dEnergy = 0, dTrust = 0;

        if (action == "train" && c.Energy < 15)
        {
            return ($"「{c.Nickname}，我现在有点累了…让我先休息一下好吗？」", "活力不足，先点「休息」恢复吧");
        }

        switch (action)
        {
            case "chat":
                dAff = 3 + Rng.Next(3);
                dMood = 4 + Rng.Next(4);
                dEnergy = -4;
                dTrust = 2;
                break;
            case "praise":
                dAff = 4 + Rng.Next(4);
                dMood = 8 + Rng.Next(5);
                dEnergy = -2;
                dTrust = 2;
                break;
            case "pat":
                dAff = 5 + Rng.Next(4);
                dMood = 6 + Rng.Next(5);
                dEnergy = -2;
                dTrust = 3;
                break;
            case "gift":
                dAff = 10 + Rng.Next(7);
                dMood = 12 + Rng.Next(6);
                dEnergy = 0;
                dTrust = 4;
                break;
            case "train":
                dAff = 6 + Rng.Next(5);
                dMood = -3 + Rng.Next(7);
                dEnergy = -15;
                dTrust = 7 + Rng.Next(5);
                break;
            case "rest":
                dAff = 2;
                dMood = 6;
                dEnergy = 28 + Rng.Next(10);
                dTrust = 1;
                break;
        }

        c.Affection = Math.Clamp(c.Affection + dAff, 0, 1000);
        c.Mood = Math.Clamp(c.Mood + dMood, 0, 100);
        c.Energy = Math.Clamp(c.Energy + dEnergy, 0, 100);
        c.Trust = Math.Clamp(c.Trust + dTrust, 0, 100);
        c.LastActiveUtc = DateTime.UtcNow;

        string reply = PickReply(c, action);
        List<string> deltas = [];
        if (dAff != 0) deltas.Add($"好感 {(dAff > 0 ? "+" : "")}{dAff}");
        if (dMood != 0) deltas.Add($"心情 {(dMood > 0 ? "+" : "")}{dMood}");
        if (dEnergy != 0) deltas.Add($"活力 {(dEnergy > 0 ? "+" : "")}{dEnergy}");
        if (dTrust != 0) deltas.Add($"默契 {(dTrust > 0 ? "+" : "")}{dTrust}");
        if (c.Level > oldLevel) deltas.Add($"🎉 晋升 {c.StageName}");

        string deltaText = string.Join(" · ", deltas);
        string actionName = action switch
        {
            "chat" => "聊天", "praise" => "夸奖", "pat" => "摸头",
            "gift" => "送礼", "train" => "特训", _ => "休息"
        };
        c.Logs.Insert(0, $"{DateTime.Now:MM-dd HH:mm}  [{actionName}]  {deltaText}");
        if (c.Logs.Count > 30) c.Logs.RemoveRange(30, c.Logs.Count - 30);
        return (reply, deltaText);
    }

    static string PickReply(CharacterProfile c, string action)
    {
        string call = string.IsNullOrWhiteSpace(c.Nickname) ? "你" : c.Nickname;
        string[] lines = (c.Persona, action) switch
        {
            ("傲娇", "chat") => [$"「哼，才不是特意在等{call}来找我说话呢。」", $"「也就勉强陪{call}聊一会儿吧。」"],
            ("傲娇", "praise") => [$"「突、突然夸我干嘛！别以为这样我就会开心！」", $"「算{call}还有点眼光啦…」"],
            ("傲娇", "pat") => [$"「喂！别随便摸头啦，发型会乱的…不过下不为例。」", $"「真是拿{call}没办法，就给摸三秒钟哦。」"],
            ("傲娇", "gift") => [$"「这、这个其实我早就想要了…谢啦，{call}。」", $"「既然你这么有诚意，我就勉为其难收下咯。」"],
            ("傲娇", "train") => [$"「这点程度怎么可能难倒我，看好了{call}！」", $"「累死了…下次特训记得准备奖励！」"],
            ("傲娇", "rest") => [$"「好吧，既然{call}都这么说了，我就稍微歇一会儿。」"],

            ("高冷", "chat") => [$"「嗯，我在听。{call}今天有什么安排？」", $"「能和你待在一起，倒也不算无聊。」"],
            ("高冷", "praise") => [$"「多谢。你的评价，我会记住。」", $"「如果是{call}说的话，我姑且相信。」"],
            ("高冷", "pat") => [$"「……仅此一次。不过你的手很暖。」", $"「别太得意忘形了，{call}。」"],
            ("高冷", "gift") => [$"「很合我心意。{call}很细心。」", $"「这份心意我收下了，下次换我回礼。」"],
            ("高冷", "train") => [$"「明白了。我会做到让你满意的标准。」", $"「专注力提升了，继续吧，{call}。」"],
            ("高冷", "rest") => [$"「静静休息片刻也不错。谢谢你，{call}。」"],

            ("元气", "chat") => [$"「{call}来啦！今天也要元气满满哦！」", $"「哇，我刚才正好在想{call}呢！」"],
            ("元气", "praise") => [$"「嘿嘿！被{call}夸奖超开心的！」", $"「耶！以后我还要更努力表现！」"],
            ("元气", "pat") => [$"「嘻嘻，{call}摸头好舒服呀～」", $"「再多摸两下也可以哦！」"],
            ("元气", "gift") => [$"「哇塞！这是给我的吗？{call}最好了！」", $"「太喜欢啦！我要好好珍藏起来！」"],
            ("元气", "train") => [$"「冲呀！特训时间到，看我的表现！」", $"「呼——虽然有点累，但感觉变强了呢！」"],
            ("元气", "rest") => [$"「充电中…马上满血复活陪{call}玩！」"],

            ("腹黑", "chat") => [$"「哦呀，{call}终于想起我了？让我猜猜你在打什么主意～」", $"「陪你聊天当然可以，不过利息怎么算呢？」"],
            ("腹黑", "praise") => [$"「嘴这么甜，{call}是不是有事想求我呀？」", $"「呵呵，你的夸奖我可都记在账本上了。」"],
            ("腹黑", "pat") => [$"「胆子不小嘛{call}…看在今天心情不错，就放过你好了。」", $"「摸完可是要负责的哦～」"],
            ("腹黑", "gift") => [$"「哎呀，真懂我的喜好。{call}越来越上道了呢。」", $"「收下这份礼物，我可就更离不开你了哦。」"],
            ("腹黑", "train") => [$"「很有趣的课题呢…下次换我来考核{call}怎么样？」", $"「配合你完成了哦，记得给我记头功。」"],
            ("腹黑", "rest") => [$"「偶尔放松一下也好，顺便想想怎么捉弄{call}。」"],

            (_, "chat") => [$"「{call}，能这样安静聊聊天真好。」", $"「不管发生什么，我都会一直陪着{call}的。」"],
            (_, "praise") => [$"「谢谢{call}，听到你这么说我好开心。」", $"「能帮上{call}的忙，我就很满足了。」"],
            (_, "pat") => [$"「嗯…{call}的手好温柔，感觉整个人都放松下来了。」", $"「只要是{call}的话，随时都可以哦。」"],
            (_, "gift") => [$"「好漂亮的礼物！谢谢{call}一直惦记着我。」", $"「我会好好珍惜这份礼物的，{call}。」"],
            (_, "train") => [$"「为了不辜负{call}的期待，我会认真完成特训的！」", $"「感觉和{call}的默契又更深了一点呢。」"],
            _ => [$"「稍微休息一下，精力马上就回来啦，谢谢{call}关心。」"]
        };
        return lines[Rng.Next(lines.Length)];
    }
}
