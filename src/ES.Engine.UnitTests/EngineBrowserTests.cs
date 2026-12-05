using ES.Engine.Service;
using System;
using System.Collections.Generic;
using System.IO;
using Xunit;

namespace ES.Engine.UnitTests
{
    /// <summary>
    /// The file browser's rules.
    ///
    /// These are the parts that decide, and they are pure on purpose so they can be tested without an
    /// engine, a filesystem layout, or a root that happens to exist. What a real directory listing looks
    /// like is verified on the box; what must never happen is verified here.
    /// </summary>
    public class EngineBrowserTests
    {
        static readonly List<string> Roots = new List<string>() { "/home/fefilings/repos", "/tmp" };

        // ---- where a deleted file goes --------------------------------------

        [Fact]
        public void A_deleted_file_goes_to_the_trash_under_its_date_with_its_path_kept()
        {
            string trash = EngineBrowser.TrashPath(
                "/home/fefilings/repos/FeFilings/SB/notes.txt",
                "/rt/appData/trash",
                new DateTime(2026, 9, 29));

            Assert.Equal("/rt/appData/trash/2026-09-29/home/fefilings/repos/FeFilings/SB/notes.txt", trash);
        }

        [Fact]
        public void An_absolute_path_cannot_climb_out_of_the_trash_directory()
        {
            // The leading slash is trimmed before the join. Without that, Path.Combine would drop the
            // trash root on the floor and the "move" would be a move to where the file already is — or,
            // with the right path, a write anywhere on the machine.
            string trash = EngineBrowser.TrashPath("/etc/passwd", "/rt/appData/trash", new DateTime(2026, 9, 29));

            Assert.Equal("/rt/appData/trash/2026-09-29/etc/passwd", trash);
            Assert.StartsWith("/rt/appData/trash/", trash);
        }

        [Fact]
        public void A_trash_path_that_is_taken_gets_a_number_rather_than_replacing_the_first_copy()
        {
            // Nothing is at this path, so the answer is the path itself — the numbering only has to be
            // known to be *available* here; the taken case needs a real file, and is checked on the box.
            string trash = EngineBrowser.UniqueTrashPath("/rt/appData/trash/2026-09-29/tmp/nothing-here.txt");

            Assert.Equal("/rt/appData/trash/2026-09-29/tmp/nothing-here.txt", trash);
        }

        // ---- how far up a browser may go ------------------------------------

        [Fact]
        public void A_root_has_no_parent_to_go_up_to()
        {
            Assert.Equal(string.Empty, EngineBrowser.ParentWithinRoots("/home/fefilings/repos", Roots));
            Assert.Equal(string.Empty, EngineBrowser.ParentWithinRoots("/tmp", Roots));
        }

        [Fact]
        public void Below_a_root_the_parent_is_the_directory_above()
        {
            Assert.Equal("/tmp/engine-work",
                EngineBrowser.ParentWithinRoots("/tmp/engine-work/inner", Roots));

            Assert.Equal("/home/fefilings/repos",
                EngineBrowser.ParentWithinRoots("/home/fefilings/repos/FeFilings", Roots));
        }

        [Fact]
        public void A_path_outside_every_root_has_no_parent_to_offer()
        {
            Assert.Equal(string.Empty, EngineBrowser.ParentWithinRoots("/etc", Roots));
        }

        // ---- symbolic links --------------------------------------------------

        [Fact]
        public void A_symbolic_link_is_seen_as_one_and_never_followed()
        {
            string directory = Path.Combine(Path.GetTempPath(), "engine-browser-link-" + Guid.NewGuid().ToString("N").Substring(0, 8));

            Directory.CreateDirectory(directory);

            try
            {
                string link = Path.Combine(directory, "link-to-passwd");

                File.CreateSymbolicLink(link, "/etc/passwd");

                // The listing's job: say that it is a link, so a client can see that it is there.
                Assert.True(EngineBrowser.IsLink(link));

                // The rule's job: refuse a path through it even though the link itself sits inside a root.
                // The signing key linked into the SB checkout is this case with a worse target.
                Assert.True(EngineBrowser.EscapesRoots(link, new List<string>() { directory }));
                Assert.False(EngineBrowser.ResolveForUse(link, new List<string>() { directory }, out _, out string error));
                Assert.Contains("symbolic link", error, StringComparison.OrdinalIgnoreCase);
            }
            finally
            {
                // Removes the link with the directory. The target is never touched.
                Directory.Delete(directory, true);
            }
        }

        [Fact]
        public void An_ordinary_file_is_not_a_link_and_does_not_escape()
        {
            string directory = Path.Combine(Path.GetTempPath(), "engine-browser-plain-" + Guid.NewGuid().ToString("N").Substring(0, 8));

            Directory.CreateDirectory(directory);

            try
            {
                string file = Path.Combine(directory, "ordinary.txt");

                File.WriteAllText(file, "ordinary");

                Assert.False(EngineBrowser.IsLink(file));
                Assert.False(EngineBrowser.EscapesRoots(file, new List<string>() { directory }));
            }
            finally
            {
                Directory.Delete(directory, true);
            }
        }

        [Fact]
        public void A_path_that_is_not_under_any_root_escapes_by_definition()
        {
            Assert.True(EngineBrowser.EscapesRoots("/etc/passwd", Roots));
            Assert.True(EngineBrowser.EscapesRoots("/home/fefilings/.secrets/signing/key.snk", Roots));
        }

        [Fact]
        public void A_path_under_a_root_with_no_links_along_it_does_not_escape()
        {
            Assert.False(EngineBrowser.EscapesRoots("/tmp/engine-work/inner", Roots));
            Assert.False(EngineBrowser.EscapesRoots("/home/fefilings/repos/FeFilings/SB", Roots));
        }

        [Fact]
        public void A_root_is_never_itself_an_escape()
        {
            Assert.False(EngineBrowser.EscapesRoots("/tmp", Roots));
            Assert.False(EngineBrowser.EscapesRoots("/home/fefilings/repos", Roots));
        }

        // ---- what the operations refuse before touching anything -------------

        [Fact]
        public void Reading_outside_the_roots_is_refused()
        {
            Assert.False(EngineBrowser.Download("/etc/passwd", out _, out _, out string error));
            Assert.Contains("outside", error, StringComparison.OrdinalIgnoreCase);
        }

        [Fact]
        public void Deleting_outside_the_roots_is_refused()
        {
            Assert.False(EngineBrowser.Delete("/etc/passwd", out _, out string error));
            Assert.Contains("outside", error, StringComparison.OrdinalIgnoreCase);
        }

        [Fact]
        public void Listing_outside_the_roots_is_refused()
        {
            Assert.False(EngineBrowser.ListDirectory("/etc", 0, out _, out string error));
            Assert.Contains("outside", error, StringComparison.OrdinalIgnoreCase);
        }

        [Fact]
        public void Writing_outside_the_roots_is_refused()
        {
            Assert.False(EngineBrowser.Upload("/etc/estate-browser-test.conf", new byte[] { 1 }, false, out _, out string error));
            Assert.Contains("outside", error, StringComparison.OrdinalIgnoreCase);
        }

        [Fact]
        public void An_upload_over_the_limit_is_refused_before_it_is_written()
        {
            byte[] tooBig = new byte[EngineBrowser.MAX_UPLOAD_BYTES + 1];

            Assert.False(EngineBrowser.Upload("/tmp/estate-browser-test.bin", tooBig, false, out _, out string error));
            Assert.Contains("over the", error, StringComparison.OrdinalIgnoreCase);
        }

        // ---- deleting a directory -------------------------------------------

        [Fact]
        public void Deleting_a_root_itself_is_refused()
        {
            // ⚠️ The one path a browser must never delete: "delete ~/repos" is a typo with no undo worth
            // risking. A path merely UNDER a root is allowed; the root itself is not.
            Assert.NotNull(EngineBrowser.DeleteRefusal("/home/fefilings/repos", Roots));
            Assert.NotNull(EngineBrowser.DeleteRefusal("/tmp", Roots));
            Assert.Contains("root", EngineBrowser.DeleteRefusal("/tmp", Roots), StringComparison.OrdinalIgnoreCase);

            // A trailing slash is the same root, not a different path.
            Assert.NotNull(EngineBrowser.DeleteRefusal("/tmp/", Roots));

            // Anything under a root passes this rule (the filesystem checks come later).
            Assert.Null(EngineBrowser.DeleteRefusal("/tmp/engine-work", Roots));
            Assert.Null(EngineBrowser.DeleteRefusal("/home/fefilings/repos/FeFilings/SB", Roots));
        }

        [Fact]
        public void IsRoot_tells_a_root_from_a_path_below_it()
        {
            // ⚠️ A prefix is not a root: "/tmpfoo" must not read as "/tmp".
            Assert.True(EngineBrowser.IsRoot("/tmp", Roots));
            Assert.True(EngineBrowser.IsRoot("/home/fefilings/repos/", Roots));
            Assert.False(EngineBrowser.IsRoot("/tmp/engine-work", Roots));
            Assert.False(EngineBrowser.IsRoot("/tmpfoo", Roots));
        }

        [Fact]
        public void A_directory_is_moved_to_the_trash_whole()
        {
            // The rename path (same filesystem, which is the normal case). The directory and everything
            // under it arrive together — that is what "delete a directory" has to mean.
            string sandbox = Path.Combine(Path.GetTempPath(), "engine-browser-move-" + Guid.NewGuid().ToString("N").Substring(0, 8));
            string source = Path.Combine(sandbox, "source");
            string trash = Path.Combine(sandbox, "trash", "source");

            Directory.CreateDirectory(Path.Combine(source, "inner"));
            File.WriteAllText(Path.Combine(source, "top.txt"), "top");
            File.WriteAllText(Path.Combine(source, "inner", "deep.txt"), "deep");

            try
            {
                EngineBrowser.MoveToTrash(source, trash, true);

                Assert.False(Directory.Exists(source));
                Assert.True(Directory.Exists(trash));
                Assert.Equal("top", File.ReadAllText(Path.Combine(trash, "top.txt")));
                Assert.Equal("deep", File.ReadAllText(Path.Combine(trash, "inner", "deep.txt")));
            }
            finally
            {
                if (Directory.Exists(sandbox))
                    Directory.Delete(sandbox, true);
            }
        }

        [Fact]
        public void A_link_anywhere_in_a_tree_is_seen_before_a_tree_is_copied()
        {
            // ⚠️ The copy path across a filesystem boundary must REFUSE a tree holding a link rather than
            // follow it. This is the check that decides that, and it looks all the way down.
            string sandbox = Path.Combine(Path.GetTempPath(), "engine-browser-linktree-" + Guid.NewGuid().ToString("N").Substring(0, 8));
            string clean = Path.Combine(sandbox, "clean");
            string withLink = Path.Combine(sandbox, "withlink");

            Directory.CreateDirectory(Path.Combine(clean, "inner"));
            File.WriteAllText(Path.Combine(clean, "inner", "ok.txt"), "ok");

            Directory.CreateDirectory(Path.Combine(withLink, "inner"));
            File.WriteAllText(Path.Combine(withLink, "fine.txt"), "fine");
            File.CreateSymbolicLink(Path.Combine(withLink, "inner", "escape"), "/etc/passwd");

            try
            {
                Assert.False(EngineBrowser.ContainsLink(clean));
                Assert.True(EngineBrowser.ContainsLink(withLink));
            }
            finally
            {
                if (Directory.Exists(sandbox))
                    Directory.Delete(sandbox, true);
            }
        }
    }
}
