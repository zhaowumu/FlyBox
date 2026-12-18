using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

namespace FlyBox;

public partial class App
{
    async Task<bool> RunChecks(string[] args)
    {
        if(args is ["--check-release",var directoryName])
        {
            string testRoot=Path.GetFullPath(directoryName);
            Directory.CreateDirectory(testRoot);
            string reportFile=Path.Combine(testRoot,"release.txt");
            try
            {
                var info=await ReleaseInfo.Latest(CancellationToken.None);
                var stage=Path.Combine(testRoot,"release-"+Guid.NewGuid().ToString("N"));
                await info.FetchPackage(stage,_=>{},CancellationToken.None);
                File.WriteAllText(reportFile,$"PASS v{info.Version} {info.Size} {info.Digest} {stage}");
                Shutdown(0);
            }
            catch(Exception ex) { File.WriteAllText(reportFile,ex.Message); Shutdown(1); }
            return true;
        }
        Palette.Apply(this,true);
        if (args is ["--check-sites", var siteDirectory])
        {
            Root=Path.GetFullPath(siteDirectory);
            Directory.CreateDirectory(Root);
            Monitor=new(this);
            Shutdown(await Checks.SitesOnline(this));
            return true;
        }
        if (args is ["--check-media", var providersPath, var provider] && provider is "providers" or "telegram")
        {
            Shutdown(await MediaChecks.Providers(Root,Path.GetFullPath(providersPath),provider));
            return true;
        }
        if (args is ["--check-media", var testPath, var mode] && mode is "local" or "public")
        {
            var installed = Root;
            Root = Path.GetFullPath(testPath);
            Shutdown(await MediaChecks.Run(this, installed, Root, mode=="public"));
            return true;
        }
        if (args is ["--check-recorder", var directory])
        {
            Shutdown(await RecorderCheck.Run(Path.GetFullPath(directory)));
            return true;
        }
        if (args is ["--check-network", var report])
        {
            Shutdown(await Checks.Inspect(report));
            return true;
        }
        if (args is ["--check", var dir])
        {
            Root = Path.GetFullPath(dir);
            Directory.CreateDirectory(Root);
            Monitor = new(this);
            try { await Checks.Run(this); Shutdown(0); }
            catch (Exception ex) { File.WriteAllText(Path.Combine(Root, "failure.txt"), ex.ToString()); Shutdown(1); }
            return true;
        }

        return false;
    }
}
