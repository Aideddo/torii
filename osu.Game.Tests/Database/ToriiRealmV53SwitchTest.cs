// Copyright (c) ppy Pty Ltd <contact@ppy.sh>. Licensed under the MIT Licence.
// See the LICENCE file in the repository root for full licence text.

using System;
using System.IO;
using System.Linq;
using NUnit.Framework;
using osu.Framework.Platform;
using osu.Game.Beatmaps;
using osu.Game.Database;
using osu.Game.Models;
using osu.Game.Rulesets;
using osu.Game.Rulesets.Osu;
using osu.Game.Scoring;
using Realms;

namespace osu.Game.Tests.Database
{
    [TestFixture]
    public partial class ToriiRealmV53SwitchTest
    {
        private static void runInHost(string testName, Action<Storage, GameHost> body)
        {
            using HeadlessGameHost host = new CleanRunHeadlessGameHost(callingMethodName: testName);
            host.Run(new CallbackGame(() => body(host.Storage, host)));
        }

        [Test]
        public void TestDefaultModeStaysAtSchema52AndDetachesCleanly()
        {
            runInHost(nameof(TestDefaultModeStaysAtSchema52AndDetachesCleanly), (storage, host) =>
            {
                Guid setId = Guid.NewGuid();

                using (var realmAccess = new RealmAccess(storage, @"client.realm", host.UpdateThread))
                {
                    Assert.That(realmAccess.IsSchemaV53, Is.False);
                    Assert.That(realmAccess.SchemaVersion, Is.EqualTo(52));

                    realmAccess.Write(r =>
                    {
                        var set = new BeatmapSetInfo
                        {
                            ID = setId,
                            Hash = "abc123",
                        };
                        r.Add(set);
                    });

                    var detached = realmAccess.Run(r => r.Find<BeatmapSetInfo>(setId)?.Detach());
                    Assert.That(detached, Is.Not.Null);
                    Assert.That(detached!.Hash, Is.EqualTo("abc123"));
                }

                // Verify on-disk schema is strictly 52 (not bumped to 53) and does NOT contain OnlineOffset:
                // 1) Dynamic read confirms OnlineOffset is absent from BeatmapSet.
                Realms.Schema.RealmSchema diskSchema;
                var dynamicConfig = new RealmConfiguration(storage.GetFullPath(@"client.realm"))
                {
                    IsDynamic = true,
                    IsReadOnly = true,
                };
                using (var inspect = Realm.GetInstance(dynamicConfig))
                {
                    diskSchema = inspect.Schema;
                    Assert.That(diskSchema.TryFindObjectSchema(@"BeatmapSet", out var beatmapSetSchema), Is.True);
                    Assert.That(beatmapSetSchema!.TryFindProperty(nameof(BeatmapSetInfo.OnlineOffset), out _), Is.False);
                }

                // 2) Attempting to open with schema version 51 proves the stored on-disk schema version is exactly 52.
                var v51Check = new RealmConfiguration(storage.GetFullPath(@"client.realm"))
                {
                    SchemaVersion = 51,
                    Schema = diskSchema,
                };
                var downgradeEx = Assert.Throws<Realms.Exceptions.RealmException>(() => Realm.GetInstance(v51Check));
                Assert.That(downgradeEx!.Message, Does.Contain("Provided schema version 51 is less than last set version 52"));
            });
        }

        [Test]
        public void TestV53OptInMigratesV52AndPreservesDataAndBackups()
        {
            runInHost(nameof(TestV53OptInMigratesV52AndPreservesDataAndBackups), (storage, host) =>
            {
                Guid setId = Guid.NewGuid();

                // 1. Start in default v52 mode with data, then opt into v53.
                using (var v52 = new RealmAccess(storage, @"client.realm", host.UpdateThread))
                {
                    v52.Write(r => r.Add(new BeatmapSetInfo { ID = setId, Hash = "keep-me-v52" }));
                    v52.EnableSchemaV53AndScheduleRecovery();
                }

                // 2. Reopen: upgrades to v53 and creates pre-v53 backup.
                using (var v53 = new RealmAccess(storage, @"client.realm", host.UpdateThread))
                {
                    Assert.That(v53.IsSchemaV53, Is.True);
                    Assert.That(v53.SchemaVersion, Is.EqualTo(53));
                    Assert.That(storage.Exists(RealmAccess.SCHEMA_V53_PENDING_FILENAME), Is.False);

                    var set = v53.Run(r => r.Find<BeatmapSetInfo>(setId)?.Detach());
                    Assert.That(set, Is.Not.Null);
                    Assert.That(set!.Hash, Is.EqualTo("keep-me-v52"));

                    // Verify OnlineOffset is persisted cleanly in v53.
                    v53.Write(r => r.Find<BeatmapSetInfo>(setId)!.OnlineOffset = -24);
                    short savedOffset = v53.Run(r => r.Find<BeatmapSetInfo>(setId)!.OnlineOffset);
                    Assert.That(savedOffset, Is.EqualTo((short)-24));
                }

                string[] backups = Directory.GetFiles(storage.GetFullPath(string.Empty), "*_pre_v53_backup_*_v52.realm");
                Assert.That(backups.Length, Is.EqualTo(1));
            });
        }

        [Test]
        public void TestTachyonNewerVersionRecoveryRestoresEvenWhenScratchV52HasScores()
        {
            runInHost(nameof(TestTachyonNewerVersionRecoveryRestoresEvenWhenScratchV52HasScores), (storage, host) =>
            {
                Guid originalSetId = Guid.NewGuid();
                Guid originalScoreId = Guid.NewGuid();

                // 1. Create a real v53 DB (simulating Tachyon opening the shared folder first).
                using (var flagStream = storage.CreateFileSafely(RealmAccess.SCHEMA_V53_FLAG_FILENAME))
                using (var writer = new StreamWriter(flagStream))
                    writer.WriteLine("temp-tachyon");

                using (var tachyon = new RealmAccess(storage, @"client.realm", host.UpdateThread))
                {
                    tachyon.Write(r =>
                    {
                        var ruleset = new RulesetInfo(@"osu", @"torii", typeof(OsuRuleset).AssemblyQualifiedName!, 0);
                        r.Add(ruleset, update: true);

                        var set = new BeatmapSetInfo
                        {
                            ID = originalSetId,
                            Hash = "tachyon-map-hash",
                            OnlineOffset = 42,
                        };
                        var map = new BeatmapInfo(ruleset, new BeatmapDifficulty(), new BeatmapMetadata { Title = "Tachyon Map" })
                        {
                            BeatmapSet = set,
                        };
                        set.Beatmaps.Add(map);
                        r.Add(set);

                        r.Add(new ScoreInfo(map, ruleset)
                        {
                            ID = originalScoreId,
                            Hash = "tachyon-score-hash",
                            RealmUser = new RealmUser { Username = "Shikkesora" },
                        });
                    });
                }

                // Remove the flag to simulate Torii v52 opening the Tachyon v53 folder.
                storage.Delete(RealmAccess.SCHEMA_V53_FLAG_FILENAME);

                // 2. Torii v52 opens: backs up v53 to client_newer_version.realm and creates empty v52 DB.
                //    Also simulate the player playing 1 scratch score in the empty v52 DB!
                using (var toriiV52 = new RealmAccess(storage, @"client.realm", host.UpdateThread))
                {
                    Assert.That(toriiV52.IsSchemaV53, Is.False);
                    Assert.That(toriiV52.TryGetNewerVersionBackupSize(out long backupBytes), Is.True);
                    Assert.That(backupBytes, Is.GreaterThan(0));
                    Assert.That(toriiV52.Run(r => r.All<BeatmapSetInfo>().Count()), Is.EqualTo(0));

                    toriiV52.Write(r =>
                    {
                        var ruleset = new RulesetInfo(@"osu", @"torii", typeof(OsuRuleset).AssemblyQualifiedName!, 0);
                        r.Add(ruleset, update: true);
                        var scratchSet = new BeatmapSetInfo { Hash = "scratch-set" };
                        var scratchMap = new BeatmapInfo(ruleset, new BeatmapDifficulty(), new BeatmapMetadata { Title = "Scratch" })
                        {
                            BeatmapSet = scratchSet,
                        };
                        scratchSet.Beatmaps.Add(scratchMap);
                        r.Add(scratchSet);
                        r.Add(new ScoreInfo(scratchMap, ruleset)
                        {
                            Hash = "scratch-score",
                            RealmUser = new RealmUser { Username = "Shikkesora" },
                        });
                    });

                    // User clicks "Switch to database v53 (Tachyon recovery)" and confirms!
                    toriiV52.EnableSchemaV53AndScheduleRecovery();
                }

                // 3. Reopen Torii: MUST restore 100% of original Tachyon v53 DB (even though v52 had a scratch score)
                //    AND preserve timestamped backups of BOTH files!
                using (var recovered = new RealmAccess(storage, @"client.realm", host.UpdateThread))
                {
                    Assert.That(recovered.IsSchemaV53, Is.True);
                    Assert.That(recovered.SchemaVersion, Is.EqualTo(53));
                    Assert.That(storage.Exists(RealmAccess.SCHEMA_V53_PENDING_FILENAME), Is.False);
                    Assert.That(storage.Exists(recovered.NewerVersionBackupFilename), Is.False);

                    var restoredSet = recovered.Run(r => r.Find<BeatmapSetInfo>(originalSetId));
                    Assert.That(restoredSet, Is.Not.Null);
                    Assert.That(recovered.Run(r => r.Find<BeatmapSetInfo>(originalSetId)!.Hash), Is.EqualTo("tachyon-map-hash"));
                    Assert.That(recovered.Run(r => r.Find<BeatmapSetInfo>(originalSetId)!.OnlineOffset), Is.EqualTo((short)42));
                    Assert.That(recovered.Run(r => r.Find<ScoreInfo>(originalScoreId)!.Hash), Is.EqualTo("tachyon-score-hash"));
                }

                string dir = storage.GetFullPath(string.Empty);
                Assert.That(Directory.GetFiles(dir, "*_pre_v53_backup_*_v52.realm").Length, Is.EqualTo(1));
                Assert.That(Directory.GetFiles(dir, "*_pre_v53_backup_*_newer_version.realm").Length, Is.EqualTo(1));
            });
        }

        [Test]
        [NUnit.Framework.Explicit("Local dry-run against a disposable temp copy of a real client_newer_version.realm (set TORII_V53_DRYRUN_SOURCE_DIR).")]
        public void TestDryRunRealTachyonBackupCopy()
        {
            string? srcDir = Environment.GetEnvironmentVariable("TORII_V53_DRYRUN_SOURCE_DIR");
            if (string.IsNullOrWhiteSpace(srcDir) || !Directory.Exists(srcDir))
                Assert.Ignore("TORII_V53_DRYRUN_SOURCE_DIR not set.");

            string srcNewer = Path.Combine(srcDir, @"client_newer_version.realm");
            string srcCurrent = Path.Combine(srcDir, @"client.realm");
            Assert.That(File.Exists(srcNewer), Is.True, $"Missing {srcNewer}");

            runInHost(nameof(TestDryRunRealTachyonBackupCopy), (storage, host) =>
            {
                string dstDir = storage.GetFullPath(string.Empty);
                File.Copy(srcNewer, Path.Combine(dstDir, @"client_newer_version.realm"), overwrite: true);
                if (File.Exists(srcCurrent))
                    File.Copy(srcCurrent, Path.Combine(dstDir, @"client.realm"), overwrite: true);

                using (var v52 = new RealmAccess(storage, @"client.realm", host.UpdateThread))
                {
                    Assert.That(v52.IsSchemaV53, Is.False);
                    Assert.That(v52.TryGetNewerVersionBackupSize(out long bytes), Is.True);
                    TestContext.Out.WriteLine($"[DRY-RUN] Detected client_newer_version.realm: {bytes / (1024d * 1024d):0.00} MB");
                    v52.EnableSchemaV53AndScheduleRecovery();
                }

                using (var recovered = new RealmAccess(storage, @"client.realm", host.UpdateThread))
                {
                    Assert.That(recovered.IsSchemaV53, Is.True);
                    Assert.That(recovered.SchemaVersion, Is.EqualTo(53));
                    Assert.That(storage.Exists(RealmAccess.SCHEMA_V53_PENDING_FILENAME), Is.False);
                    Assert.That(storage.Exists(recovered.NewerVersionBackupFilename), Is.False);

                    var counts = recovered.Run(r => new
                    {
                        BeatmapSets = r.All<BeatmapSetInfo>().Count(),
                        Beatmaps = r.All<BeatmapInfo>().Count(),
                        Scores = r.All<ScoreInfo>().Count(),
                        Skins = r.All<osu.Game.Skinning.SkinInfo>().Count(),
                        Collections = r.All<osu.Game.Collections.BeatmapCollection>().Count(),
                        SampleSet = r.All<BeatmapSetInfo>().FirstOrDefault()?.Detach(),
                    });

                    TestContext.Out.WriteLine($"[DRY-RUN] RECOVERED OK! BeatmapSets={counts.BeatmapSets}, Beatmaps={counts.Beatmaps}, Scores={counts.Scores}, Skins={counts.Skins}, Collections={counts.Collections}, SampleHash={counts.SampleSet?.Hash}");
                    Assert.That(counts.BeatmapSets, Is.GreaterThan(0));
                }

                Assert.That(Directory.GetFiles(dstDir, "*_pre_v53_backup_*_newer_version.realm").Length, Is.EqualTo(1));
            });
        }

        private partial class CallbackGame : Framework.Game
        {
            public CallbackGame(Action work)
            {
                Scheduler.Add(() =>
                {
                    work();
                    Exit();
                });
            }
        }
    }
}
