using RePlays.Capture;
using RePlays.Library;
using System;
using System.IO;
using System.Linq;
using Xunit;

namespace RePlays.Tests {
    public class StorageWiringTests {
        [Fact]
        public void The_settings_the_application_has_always_had_become_the_policy_and_the_library_ones_are_added() {
            var library = new LibrarySettings();
            library.trash.retentionDays = 7;
            library.trash.maxSizeGb = 20;
            library.retention.protectAlbumItems = true;
            library.retention.includeAutoClips = true;
            library.retention.writeGuardMinutes = 3;
            var policy = RetentionPolicyFactory.From(false, 50, 30, library);
            Assert.False(policy.AutoManageSpace);
            Assert.Equal((50, 30), (policy.ManageSpaceLimitGb, policy.ManageTimeLimitDays));
            Assert.Equal((7, 20), (policy.TrashRetentionDays, policy.TrashMaxSizeGb));
            Assert.True(policy.ProtectAlbumItems);
            Assert.True(policy.IncludeAutoClips);
            Assert.Equal(3, policy.WriteGuardMinutes);
            Assert.True(policy.TrashEnabled);
        }

        [Fact]
        public void With_the_trash_turned_off_what_the_user_deletes_is_deleted_for_good()
        {
            using var h = new ListingHarness();
            h.Populate();
            h.Indexed("All Games", "Latest");
            var service = new LibraryService(h.Facade, h.Services, () => new DateTime(2026, 12, 16, 12, 0, 0, DateTimeKind.Utc)) {
                PolicyProvider = () => new RetentionPolicy { TrashEnabled = false },
                Volumes = new FixedVolume(VolumeInfo.Unknown),
            };
            var item = h.Facade.Store.Items.First(i => i.Kind == MediaKind.Session && i.Rel.StartsWith("Valorant/"));
            var result = service.Mutate(new MutateRequest { Op = "trash", Target = new MutateTarget { Ids = [item.Id] } });
            Assert.Equal(1, result.Ok);
            Assert.False(File.Exists(Path.Combine(h.Root, item.Rel.Replace('/', Path.DirectorySeparatorChar))));
            Assert.Empty(h.Facade.Store.Trash);
            Assert.Null(h.Facade.Store.Find(item.Id));
        }

        [Fact]
        public void The_storage_page_gets_the_space_and_the_trash_in_one_answer()
        {
            using var h = new ListingHarness();
            h.Populate();
            h.Indexed("All Games", "Latest");
            var service = new LibraryService(h.Facade, h.Services, () => new DateTime(2026, 12, 16, 12, 0, 0, DateTimeKind.Utc)) { Volumes = new FixedVolume(new VolumeInfo { Known = true, TotalBytes = 1000, FreeBytes = 10 }) };
            var item = h.Facade.Store.Items.First(i => i.Kind == MediaKind.Session && i.Rel.StartsWith("Valorant/"));
            service.Mutate(new MutateRequest { Op = "trash", Target = new MutateTarget { Ids = [item.Id] } });
            var info = service.StorageInfo();
            Assert.True(info.Overview.LowDisk);
            Assert.Single(info.Trash.Items);
            Assert.Equal(info.Trash.Bytes, info.Overview.Trash.Bytes);
            Assert.True(info.Trash.SpaceNotFreed);
        }
    }
}
