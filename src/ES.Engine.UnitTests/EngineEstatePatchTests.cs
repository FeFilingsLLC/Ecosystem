using ES.Engine.Service;

namespace ES.Engine.UnitTests
{
    /// <summary>
    /// `patch_on_host` — P3 of `plans/START_HERE_run_on_host_plan.md`.
    ///
    /// The property that matters most: **a patch either changes exactly the one place it named, or it
    /// changes nothing at all.** These tests are the reason that claim is worth anything, because the
    /// failure it prevents — a plausible edit landing on the wrong line of a remote config file — is
    /// silent until something breaks.
    /// </summary>
    [Collection("engine")]
    public class EngineEstatePatchTests
    {
        private const string Opened = "optiplex-two,orin-nano,pi-two";

        private const string UnitFile =
            "[Unit]\n" +
            "Description=LiquidSteel\n" +
            "After=network.target\n" +
            "\n" +
            "[Service]\n" +
            "WorkingDirectory=/home/fefilings/liquidsteel-server\n" +
            "ExecStart=/usr/bin/dotnet LiquidSteel.dll\n" +
            "Restart=always\n";

        // ------------------------------------------------------------------ the exact-match rule

        [Fact]
        public void A_patch_that_matches_once_changes_exactly_that_place()
        {
            Assert.True(EngineEstate.ApplyOnce(UnitFile, "Restart=always", "Restart=on-failure",
                                               out string updated, out _));

            Assert.Contains("Restart=on-failure", updated);
            Assert.DoesNotContain("Restart=always", updated);

            // Everything else is untouched, character for character.
            Assert.Equal(UnitFile.Replace("Restart=always", "Restart=on-failure"), updated);
        }

        [Fact]
        public void A_patch_whose_text_is_no_longer_there_changes_nothing()
        {
            Assert.False(EngineEstate.ApplyOnce(UnitFile, "Restart=no-such-line", "x",
                                                out string updated, out string error));

            Assert.Contains("not in the file any more", error);
            Assert.Equal(UnitFile, updated);
        }

        [Fact]
        public void A_patch_whose_text_appears_twice_is_refused_rather_than_guessed()
        {
            // This is the one that matters: changing the wrong occurrence is invisible in the result.
            // "LiquidSteel" is in both the Description and the ExecStart line of the fixture above —
            // exactly the shape of a real near-miss.
            Assert.False(EngineEstate.ApplyOnce(UnitFile, "LiquidSteel", "LiquidSteelMedia",
                                                out string updated, out string error));

            Assert.Contains("more than once", error);
            Assert.Equal(UnitFile, updated);          // refused means UNCHANGED
        }

        [Fact]
        public void An_empty_search_text_is_refused()
        {
            Assert.False(EngineEstate.ApplyOnce(UnitFile, "", "x", out string updated, out string error));
            Assert.Contains("empty", error);
            Assert.Equal(UnitFile, updated);
        }

        [Fact]
        public void Removing_a_line_is_a_patch_with_an_empty_replacement()
        {
            Assert.True(EngineEstate.ApplyOnce(UnitFile, "After=network.target\n", "",
                                               out string updated, out _));

            Assert.DoesNotContain("After=network.target", updated);
        }

        // ------------------------------------------------------------------------- where it may land

        [Fact]
        public void A_plain_absolute_path_is_allowed()
        {
            Assert.True(EngineEstate.TryPatchPath("/etc/systemd/system/liquidsteel.service", out string cleaned, out _));
            Assert.Equal("/etc/systemd/system/liquidsteel.service", cleaned);

            Assert.True(EngineEstate.TryPatchPath("/home/fefilings/dropper/appsettings.json", out _, out _));
        }

        [Theory]
        [InlineData("etc/hosts")]                                  // not absolute
        [InlineData("/etc/../etc/shadow")]                         // traversal
        [InlineData("/etc/systemd/system/a b.service")]            // space
        [InlineData("/etc/systemd/system/x'; rm -rf /; echo '")]   // the path becomes a script
        [InlineData("/etc/systemd/system/*.service")]              // glob
        [InlineData("")]
        public void A_path_that_is_not_a_plain_absolute_file_is_refused(string path)
        {
            Assert.False(EngineEstate.TryPatchPath(path, out _, out string error));
            Assert.NotEqual("", error);
        }

        [Theory]
        [InlineData("/etc/nginx/sites-available/liquidsteel")]
        [InlineData("/etc/nginx/sites-enabled/kb-web")]
        [InlineData("/etc/ssl/certs/hermes.crt")]
        [InlineData("/var/www/homelab/services.json")]
        [InlineData("/home/fefilings/ops/ca/fe-ca.py")]
        public void A_patch_cannot_land_on_the_surface_or_the_pki(string path)
        {
            // Same line as exec: the exposed surface and the PKI are the owner's, whether the change
            // arrives as a command or as a one-line edit.
            Assert.False(EngineEstate.TryPatchPath(path, out _, out string error));
            Assert.Contains("Refused", error);
        }

        [Theory]
        [InlineData("/etc/shadow")]
        [InlineData("/home/fefilings/.secrets/discord.env")]
        public void A_patch_cannot_land_on_a_credential(string path)
        {
            Assert.False(EngineEstate.TryPatchPath(path, out _, out string error));
        }

        // ------------------------------------------------------------- and on a host opened to it

        [Fact]
        public void A_patch_only_lands_on_a_host_the_owner_has_opened()
        {
            Assert.True(EngineEstate.IsWriteHost("optiplex-two", Opened, out _));
            Assert.False(EngineEstate.IsWriteHost("pi-one", Opened, out _));
        }

        // ------------------------------------------------------------------------------ the diff

        [Fact]
        public void The_diff_shows_the_changed_line_with_context()
        {
            string after = UnitFile.Replace("Restart=always", "Restart=on-failure");
            string diff = EngineEstate.DescribeChange(UnitFile, after);

            Assert.Contains("- Restart=always", diff);
            Assert.Contains("+ Restart=on-failure", diff);
            Assert.Contains("WorkingDirectory=/home/fefilings/liquidsteel-server", diff);   // context
            Assert.DoesNotContain("Description=LiquidSteel", diff);                          // not the whole file
        }

        [Fact]
        public void The_diff_of_no_change_says_so_plainly()
        {
            string diff = EngineEstate.DescribeChange(UnitFile, UnitFile);

            Assert.Contains("lines", diff);
            Assert.DoesNotContain("+ ", diff);
            Assert.DoesNotContain("- ", diff);
        }
    }
}
