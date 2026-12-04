using System;
using System.IO;
using System.IO.Compression;
using System.Reflection;
using System.Runtime.Loader;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Xunit;

namespace BazaarCore.Tests;

/// <summary>
/// 回归测试：确保 VanillaRuntimeHotpathPatches 绝不再长期占用 GameData.db 文件句柄，
/// 且 DataDownloader.UnzipFile 安全互斥封装在 304 跳过、热更新覆写与并发读取场景下均不触发 Windows Sharing violation。
/// </summary>
public sealed class GameDataUnzipLockRegressionTests
{
    private static readonly object ResolverLock = new();
    private static bool s_resolverInstalled;
    private static string? s_launcherDir;
    private static string? s_bepCoreDir;
    private static string? s_managedDir;

    [Fact]
    public async Task CardDbState_ShouldNotHoldPersistentSqliteConnection_AndSafeUnzipShouldBeLockSafe()
    {
        Type patchesType = LoadVanillaRuntimeHotpathPatchesType();

        // 1. 结构性断言：CardDbState 不得再包含 PersistentConn 字段，防止重新引入常驻文件句柄
        Type? cardDbStateType = patchesType.GetNestedType("CardDbState", BindingFlags.NonPublic);
        Assert.NotNull(cardDbStateType);
        Assert.Null(cardDbStateType!.GetField("PersistentConn", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic));

        // 2. 确认 DataDownloader.UnzipFile 前置钩子、AllowInteractionIgnoringSimHandlers 防自锁钩子与安全解压方法存在
        MethodInfo? unzipPrefix = patchesType.GetMethod("DataDownloaderUnzipFilePrefix", BindingFlags.Static | BindingFlags.NonPublic);
        Assert.NotNull(unzipPrefix);

        MethodInfo? allowInteractPrefix = patchesType.GetMethod("BoardAllowInteractionIgnoringSimHandlersPrefix", BindingFlags.Static | BindingFlags.NonPublic);
        Assert.NotNull(allowInteractPrefix);

        MethodInfo? compileBoardTrans = patchesType.GetMethod("TryCompileBoardIsTransitioningGetter", BindingFlags.Static | BindingFlags.NonPublic);
        Assert.NotNull(compileBoardTrans);
        Assert.NotNull(compileBoardTrans!.Invoke(null, null));

        MethodInfo? safeUnzipMi = patchesType.GetMethod("SafeUnzipArchiveWithLock", BindingFlags.Static | BindingFlags.Public);
        Assert.NotNull(safeUnzipMi);
        var safeUnzip = (Func<string, bool>)Delegate.CreateDelegate(typeof(Func<string, bool>), safeUnzipMi!);

        FieldInfo? rwLockField = patchesType.GetField("s_gameDataDbRwLock", BindingFlags.Static | BindingFlags.NonPublic);
        Assert.NotNull(rwLockField);
        var rwLock = Assert.IsType<ReaderWriterLockSlim>(rwLockField!.GetValue(null));

        FieldInfo? genField = patchesType.GetField("s_gameDataDbGeneration", BindingFlags.Static | BindingFlags.NonPublic);
        Assert.NotNull(genField);

        string tempDir = Path.Combine(Path.GetTempPath(), "bazaar_unzip_lock_test_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        try
        {
            string zipPath = Path.Combine(tempDir, "GameData.db.zip");
            string dbPath = Path.Combine(tempDir, "GameData.db");

            CreateSingleEntryZip(zipPath, "GameData.db", Encoding.UTF8.GetBytes("GAMEDATA_V1_PAYLOAD_CONTENT"), new DateTimeOffset(2026, 11, 6, 12, 45, 12, TimeSpan.Zero));

            // 场景 A：首次解压（目标文件尚不存在）应真正执行解压并递增代际版本号
            long genBeforeFirst = Convert.ToInt64(genField!.GetValue(null));
            Assert.True(safeUnzip(zipPath));
            Assert.True(File.Exists(dbPath));
            Assert.Equal("GAMEDATA_V1_PAYLOAD_CONTENT", File.ReadAllText(dbPath));
            long genAfterFirst = Convert.ToInt64(genField.GetValue(null));
            Assert.True(genAfterFirst > genBeforeFirst);

            // 场景 B：304 Not Modified 场景（目标文件长度与时间戳与压缩包一致）
            // 即便此时存在独占写互斥的只读文件句柄（模拟外部读取器），也应安全跳过冗余覆写且绝不抛 IOException
            using (var externalReader = new FileStream(dbPath, FileMode.Open, FileAccess.Read, FileShare.Read))
            {
                bool extractedAgain = safeUnzip(zipPath);
                Assert.False(extractedAgain);
                Assert.Equal(genAfterFirst, Convert.ToInt64(genField.GetValue(null)));
            }

            // 场景 C：服务端推送新版 GameData.db.zip，同时另一线程正处于 s_gameDataDbRwLock 读锁与只读打开窗口内
            // 写锁应安全等待读线程释放句柄后再完成覆写，零 Sharing violation
            CreateSingleEntryZip(zipPath, "GameData.db", Encoding.UTF8.GetBytes("GAMEDATA_V2_UPDATED_PAYLOAD_LONGER"), new DateTimeOffset(2026, 12, 4, 12, 30, 0, TimeSpan.Zero));

            using var readerEntered = new ManualResetEventSlim(false);
            Task readerTask = Task.Run(() =>
            {
                rwLock.EnterReadLock();
                try
                {
                    using var fs = new FileStream(dbPath, FileMode.Open, FileAccess.Read, FileShare.Read);
                    readerEntered.Set();
                    Thread.Sleep(120);
                }
                finally
                {
                    rwLock.ExitReadLock();
                }
            });

            Assert.True(readerEntered.Wait(TimeSpan.FromSeconds(5)));
            bool extractedUpdate = safeUnzip(zipPath);
            await readerTask.WaitAsync(TimeSpan.FromSeconds(5));

            Assert.True(extractedUpdate);
            Assert.Equal("GAMEDATA_V2_UPDATED_PAYLOAD_LONGER", File.ReadAllText(dbPath));
            Assert.True(Convert.ToInt64(genField.GetValue(null)) > genAfterFirst);
        }
        finally
        {
            try { Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }

    private static void CreateSingleEntryZip(string zipPath, string entryName, byte[] payload, DateTimeOffset lastWriteTime)
    {
        if (File.Exists(zipPath)) File.Delete(zipPath);
        using var archive = ZipFile.Open(zipPath, ZipArchiveMode.Create);
        ZipArchiveEntry entry = archive.CreateEntry(entryName, CompressionLevel.Fastest);
        entry.LastWriteTime = lastWriteTime;
        using Stream es = entry.Open();
        es.Write(payload, 0, payload.Length);
    }

    private static Type LoadVanillaRuntimeHotpathPatchesType()
    {
        string repoRoot = TestInfrastructure.SharedGameDataFixture.Shared.RepoRoot;
        string launcherDll = Path.Combine(repoRoot, "src", "BazaarLauncher", "bin", "Release", "netstandard2.1", "BazaarLauncher.dll");
        if (!File.Exists(launcherDll))
        {
            launcherDll = Path.Combine(repoRoot, "src", "BazaarLauncher", "bin", "Debug", "netstandard2.1", "BazaarLauncher.dll");
        }
        Assert.True(File.Exists(launcherDll), $"未找到已构建的 BazaarLauncher.dll：{launcherDll}");

        string bepCoreDir = Path.Combine(repoRoot, "ext", "bepinex", "extracted", "BepInEx", "core");
        string? managedDir = ResolveManagedDir(repoRoot);

        lock (ResolverLock)
        {
            s_launcherDir = Path.GetDirectoryName(launcherDll);
            s_bepCoreDir = bepCoreDir;
            s_managedDir = managedDir;

            if (!s_resolverInstalled)
            {
                AssemblyLoadContext.Default.Resolving += (_, name) =>
                {
                    string dll = name.Name + ".dll";
                    string?[] dirs = { s_launcherDir, s_bepCoreDir, s_managedDir };
                    foreach (string? dir in dirs)
                    {
                        if (string.IsNullOrWhiteSpace(dir)) continue;
                        string candidate = Path.Combine(dir, dll);
                        if (File.Exists(candidate))
                        {
                            return AssemblyLoadContext.Default.LoadFromAssemblyPath(candidate);
                        }
                    }
                    return null;
                };
                s_resolverInstalled = true;
            }
        }

        Assembly asm = AssemblyLoadContext.Default.LoadFromAssemblyPath(launcherDll);
        return asm.GetType("BazaarLauncher.Modules.VanillaRuntimeHotpathPatches", throwOnError: true)!;
    }

    private static string? ResolveManagedDir(string repoRoot)
    {
        static bool HasFullManagedRuntime(string? dir) =>
            !string.IsNullOrWhiteSpace(dir)
            && File.Exists(Path.Combine(dir, "UnityEngine.CoreModule.dll"))
            && File.Exists(Path.Combine(dir, "TheBazaarRuntime.dll"));

        string? env = Environment.GetEnvironmentVariable("BAZAAR_MANAGED_DIR");
        if (HasFullManagedRuntime(env))
        {
            return env;
        }

        string extManaged = Path.Combine(repoRoot, "ext", "Managed");
        if (HasFullManagedRuntime(extManaged))
        {
            return extManaged;
        }

        foreach (string candidate in new[]
        {
            @"<THE_BAZAAR_GAME_DIR>\TheBazaar_Data\Managed",
            @"C:\Program Files (x86)\Steam\steamapps\common\The Bazaar\TheBazaar_Data\Managed",
            @"<THE_BAZAAR_GAME_DIR>\TheBazaar_Data\Managed",
        })
        {
            if (HasFullManagedRuntime(candidate))
            {
                return candidate;
            }
        }

        return null;
    }
}
