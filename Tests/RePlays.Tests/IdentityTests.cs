using System;
using System.IO;
using RePlays.Identity;
using Xunit;

namespace RePlays.Tests {
    public class AppIdentityTests {
        [Fact]
        public void NothingIsReadFromTheRepositoryOfRePlays() {
            Assert.Equal("https://github.com/lxiso/Playreel", AppIdentity.RepositoryUrl);
            Assert.Equal("https://api.github.com/repos/lxiso/Playreel/contents/Resources/detections/a.json", AppIdentity.DetectionsApiUrl("a.json"));
            Assert.Equal("https://raw.githubusercontent.com/lxiso/Playreel/main/Resources/detections/a.json", AppIdentity.DetectionsDownloadUrl("a.json"));
        }

        // both apps open at the same time: what only one of them can hold is not shared
        [Fact]
        public void WhatOnlyOneAppCanHoldIsNotTheOneOfRePlays() {
            Assert.NotEqual(@"Global\RePlays", AppIdentity.InstanceMutex);
            Assert.DoesNotContain(AppIdentity.DataFolder, AppIdentity.FormerDataFolders);
            int[] ports = [AppIdentity.InstancePort, AppIdentity.WebServerPort, AppIdentity.Cs2Port];
            Assert.Equal(3, new System.Collections.Generic.HashSet<int>(ports).Count);
            Assert.DoesNotContain(ports, port => port is 3333 or 3001 or 1337);
        }

        // the two places outside the code that repeat a port
        [Fact]
        public void TheInterfaceAndTheCs2FileUseThePortsOfTheApp() {
            string root = AppContext.BaseDirectory;
            while (!File.Exists(Path.Combine(root, "RePlays.csproj"))) root = Path.GetDirectoryName(root);
            Assert.Contains($"ws://localhost:{AppIdentity.WebServerPort}/ws", File.ReadAllText(Path.Combine(root, "ClientApp/src/helpers/messenger.ts")));
            Assert.Contains($"\"http://localhost:{AppIdentity.Cs2Port}\"", File.ReadAllText(Path.Combine(root, "Resources/cs2.cfg")));
        }
    }

    public sealed class DataFolderImportTests : IDisposable {
        readonly string root = Directory.CreateTempSubdirectory("gamerec-import").FullName;
        string Source => Path.Combine(root, "RePlays");
        string Destination => Path.Combine(root, "Playreel");

        public void Dispose() => Directory.Delete(root, true);

        void Write(string path, string text) {
            string file = Path.Combine(Source, path);
            Directory.CreateDirectory(Path.GetDirectoryName(file));
            File.WriteAllText(file, text);
        }

        string Read(string path) => File.ReadAllText(Path.Combine(Destination, path));

        [Fact]
        public void CopiesTheDataAndLeavesRePlaysAsItWas() {
            Write("userSettings.json", "settings");
            Write("library/store.json", "library");
            Write("projects/a.json", "project");
            Write("EBWebView/Default/x", "profile");
            Write("logs.txt", "log");
            Write("preview-cache/p.m4a", "sound");

            Assert.StartsWith("Copied", DataFolderImport.Run(Source, Destination));

            Assert.Equal("settings", Read("userSettings.json"));
            Assert.Equal("library", Read("library/store.json"));
            Assert.Equal("project", Read("projects/a.json"));
            Assert.Equal("profile", Read("EBWebView/Default/x"));
            Assert.False(File.Exists(Path.Combine(Destination, "logs.txt")));
            Assert.False(Directory.Exists(Path.Combine(Destination, "preview-cache")));
            Assert.Equal(6, Directory.GetFiles(Source, "*", SearchOption.AllDirectories).Length);
        }

        [Fact]
        public void DoesNotTouchTheSettingsPlayreelAlreadyHas() {
            Write("userSettings.json", "of RePlays");
            Directory.CreateDirectory(Destination);
            File.WriteAllText(Path.Combine(Destination, "userSettings.json"), "of Playreel");

            Assert.Null(DataFolderImport.Run(Source, Destination));
            Assert.Equal("of Playreel", Read("userSettings.json"));
        }

        // both are there: the data of the former name is the newer one, it was made from RePlays
        [Fact]
        public void TheDataOfTheFormerNameComesBeforeTheOneOfRePlays() {
            Write("userSettings.json", "of RePlays");
            string former = Path.Combine(root, "GameRec");
            Directory.CreateDirectory(Path.Combine(former, "projects"));
            File.WriteAllText(Path.Combine(former, "userSettings.json"), "of GameRec");
            File.WriteAllText(Path.Combine(former, "projects", "a.json"), "project");
            Assert.Equal(["GameRec", "RePlays"], AppIdentity.FormerDataFolders);

            Assert.Contains(former, DataFolderImport.RunFirst([former, Source], Destination));

            Assert.Equal("of GameRec", Read("userSettings.json"));
            Assert.Equal("project", Read("projects/a.json"));
            Assert.Equal("of GameRec", File.ReadAllText(Path.Combine(former, "userSettings.json")));
            Assert.True(File.Exists(Path.Combine(former, "projects", "a.json")));
        }

        [Fact]
        public void UsesRePlaysWhenThereIsNoFormerName() {
            Write("userSettings.json", "of RePlays");
            Assert.StartsWith("Copied", DataFolderImport.RunFirst([Path.Combine(root, "GameRec"), Source], Destination));
            Assert.Equal("of RePlays", Read("userSettings.json"));
        }

        [Fact]
        public void DoesNotFallBackToRePlaysWhenTheFormerDataCannotBeCopied() {
            Write("userSettings.json", "of RePlays");
            string former = Path.Combine(root, "GameRec");
            Directory.CreateDirectory(former);
            string locked = Path.Combine(former, "store.json");
            File.WriteAllText(Path.Combine(former, "userSettings.json"), "of GameRec");
            File.WriteAllText(locked, "library");
            using (new FileStream(locked, FileMode.Open, FileAccess.ReadWrite, FileShare.None)) {
                Assert.StartsWith("Could not copy", DataFolderImport.RunFirst([former, Source], Destination));
            }
            Assert.False(File.Exists(Path.Combine(Destination, "userSettings.json")));
        }

        [Fact]
        public void DoesNothingWithoutRePlays() {
            Assert.Null(DataFolderImport.Run(Source, Destination));
            Assert.False(Directory.Exists(Destination));
        }

        [Fact]
        public void FinishesACopyThatWasInterrupted() {
            Write("userSettings.json", "settings");
            Write("library/store.json", "whole");
            Directory.CreateDirectory(Path.Combine(Destination, "library"));
            File.WriteAllText(Path.Combine(Destination, "library/store.json"), "wh");

            Assert.StartsWith("Copied", DataFolderImport.Run(Source, Destination));
            Assert.Equal("whole", Read("library/store.json"));
        }

        [Fact]
        public void AFileInUseOnlyMattersOutsideTheProfileOfTheInterface() {
            Write("userSettings.json", "settings");
            Write("EBWebView/lock", "x");
            using (new FileStream(Path.Combine(Source, "EBWebView/lock"), FileMode.Open, FileAccess.ReadWrite, FileShare.None)) {
                Assert.Contains("1 files", DataFolderImport.Run(Source, Destination));
            }
            Assert.Equal("settings", Read("userSettings.json"));

            Directory.Delete(Destination, true);
            Write("library/store.json", "library");
            using (new FileStream(Path.Combine(Source, "library/store.json"), FileMode.Open, FileAccess.ReadWrite, FileShare.None)) {
                Assert.StartsWith("Could not copy", DataFolderImport.Run(Source, Destination));
            }
            Assert.False(File.Exists(Path.Combine(Destination, "userSettings.json")));
        }
    }
}
