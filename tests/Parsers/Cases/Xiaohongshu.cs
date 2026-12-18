using System;
using System.Linq;
using System.Text.Json;
using FlyBox.Parsers;

namespace FlyBox.Tests;

internal static partial class ParserChecks
{
    static void Xiaohongshu()
    {
        var xhs=new Uri("https://www.xiaohongshu.com/explore/ff");
        var photos=MediaLinks.Native(xhs,xhs,"""window.__INITIAL_STATE__={"note":{"noteId":"ff","desc":"undefined","extra":undefined,"imageList":[{"urlDefault":"https://cdn.example/a"},{"urlDefault":"https://cdn.example/b"}]}}""");
        Check(photos.Count==2 && photos[1].Photo && photos[0].Title=="undefined","XHS gallery");
        var note=MediaLinks.Native(xhs,xhs,"""window.__INITIAL_STATE__={"note":{"noteId":"ff","type":"video","video":{"media":{"stream":{"h264":[{"masterUrl":"https://cdn.example/clip"}]}}}}}""").Single();
        Check(note.File?.AbsolutePath=="/clip","XHS movie");
    }
}
