using System;
using System.Collections.Generic;

namespace FlyBox;

internal sealed class CompanionImageMeta
{
    public string Path { get; set; } = "";
    public string Creator { get; set; } = "";
    public int Rating { get; set; }
    public List<string> Tags { get; set; } = [];
    public string? CharacterId { get; set; }
}

internal sealed class CharacterProfile
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N")[..10];
    public string Name { get; set; } = "";
    public string Nickname { get; set; } = "主人";
    public string Persona { get; set; } = "温柔";
    public string Bio { get; set; } = "";
    public List<string> Tags { get; set; } = [];
    public string AvatarPath { get; set; } = "";
    public List<string> Gallery { get; set; } = [];
    public int Affection { get; set; } = 10;
    public int Mood { get; set; } = 75;
    public int Energy { get; set; } = 85;
    public int Trust { get; set; } = 10;
    public DateTime LastActiveUtc { get; set; } = DateTime.UtcNow;
    public List<string> Logs { get; set; } = [];

    public int Level => Affection switch
    {
        >= 400 => 5,
        >= 220 => 4,
        >= 110 => 3,
        >= 45 => 2,
        _ => 1
    };

    public string StageName => Level switch
    {
        5 => "Lv.5 羁绊",
        4 => "Lv.4 信赖",
        3 => "Lv.3 亲近",
        2 => "Lv.2 熟识",
        _ => "Lv.1 初遇"
    };
}

internal sealed class CompanionState
{
    public string? ActiveCharacterId { get; set; }
    public string? PetCharacterId { get; set; }
    public List<CharacterProfile> Characters { get; set; } = [];
    public Dictionary<string, CompanionImageMeta> Images { get; set; } = new(StringComparer.OrdinalIgnoreCase);
}
