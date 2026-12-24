using NestDeck.Core.AI;
using NestDeck.Ssh.Completion;

namespace NestDeck.Ssh.Tests.Completion;

[TestClass]
public sealed class PosixCompletionCatalogTests
{
    [TestMethod]
    public void GetCommands_ReturnsOrdinalPrefixMatches()
    {
        var matches = PosixCompletionCatalog.GetCommands("c");

        CollectionAssert.AreEqual(
            new[] { "cat", "cd", "curl" },
            matches.Select(candidate => candidate.InsertText).ToArray());
        Assert.IsTrue(matches.All(candidate => candidate.Kind == PosixCompletionKind.Command));
        Assert.IsTrue(matches.All(candidate => candidate.DisplayText == candidate.InsertText));
        Assert.AreEqual(0, PosixCompletionCatalog.GetCommands("C").Count);
        Assert.AreEqual(0, PosixCompletionCatalog.GetCommands("missing").Count);
    }

    [TestMethod]
    public void GetCommands_PrefixDoReturnsThePublicChineseExamples()
    {
        var matches = PosixCompletionCatalog.GetCommands("do");

        CollectionAssert.AreEqual(
            new[]
            {
                "do-release-upgrade",
                "docker",
                "docker-compose",
                "doctl",
                "dog",
                "doggo",
                "doppler",
                "dos2unix",
            },
            matches.Select(candidate => candidate.InsertText).ToArray());
        Assert.IsTrue(matches.All(candidate =>
            !string.IsNullOrWhiteSpace(candidate.BuiltInChineseDescription)));
        Assert.AreEqual(
            "适用于容器的自给式运行时",
            matches.Single(candidate => candidate.InsertText == "docker")
                .BuiltInChineseDescription);
    }

    [TestMethod]
    public void GetSubcommands_ReturnsOnlyKnownCommandChildren()
    {
        var matches = PosixCompletionCatalog.GetSubcommands("systemctl", "list-");

        CollectionAssert.AreEqual(
            new[] { "list-unit-files", "list-units" },
            matches.Select(candidate => candidate.InsertText).ToArray());
        Assert.IsTrue(matches.All(candidate =>
            candidate.Kind == PosixCompletionKind.Subcommand &&
            candidate.SourceId == "systemd:systemctl.1"));
        Assert.AreEqual(0, PosixCompletionCatalog.GetSubcommands("ls", "").Count);
        Assert.AreEqual(0, PosixCompletionCatalog.GetSubcommands("unknown", "").Count);
    }

    [TestMethod]
    public void GetOptions_HonorsSubcommandScopeAndPlacement()
    {
        var listUnits = PosixCompletionCatalog.GetOptions("systemctl", "--", "list-units");
        CollectionAssert.AreEqual(
            new[] { "--all", "--failed", "--no-legend", "--no-pager", "--type" },
            listUnits.Select(candidate => candidate.InsertText).ToArray());

        var status = PosixCompletionCatalog.GetOptions("systemctl", "--", "status");
        CollectionAssert.AreEqual(
            new[] { "--no-pager" },
            status.Select(candidate => candidate.InsertText).ToArray());

        var beforeIpSubcommand = PosixCompletionCatalog.GetOptions("ip", "-");
        CollectionAssert.AreEqual(
            new[] { "-4", "-6", "-br", "-j", "-o", "-s" },
            beforeIpSubcommand.Select(candidate => candidate.InsertText).ToArray());
        Assert.AreEqual(0, PosixCompletionCatalog.GetOptions("ip", "-", "address").Count);
        Assert.AreEqual(0, PosixCompletionCatalog.GetOptions("systemctl", "--", "unknown").Count);
        Assert.AreEqual(0, PosixCompletionCatalog.GetOptions("ls", "-", "anything").Count);
        Assert.AreEqual(0, PosixCompletionCatalog.GetOptions("man", "-P").Count);
    }

    [TestMethod]
    public void GetOptionValues_ReturnsOnlyApplicableEnumerations()
    {
        var colors = PosixCompletionCatalog.GetOptionValues("ls", "--color", "");
        CollectionAssert.AreEqual(
            new[] { "always", "auto", "never" },
            colors.Select(candidate => candidate.InsertText).ToArray());

        var always = PosixCompletionCatalog.GetOptionValues("grep", "--color", "al");
        CollectionAssert.AreEqual(
            new[] { "always" },
            always.Select(candidate => candidate.InsertText).ToArray());

        var unitTypes = PosixCompletionCatalog.GetOptionValues(
            "systemctl",
            "--type",
            "",
            "list-units");
        CollectionAssert.AreEqual(
            new[] { "mount", "service", "socket", "target", "timer" },
            unitTypes.Select(candidate => candidate.InsertText).ToArray());

        Assert.AreEqual(
            0,
            PosixCompletionCatalog.GetOptionValues("systemctl", "--type", "", "status").Count);
        Assert.AreEqual(
            0,
            PosixCompletionCatalog.GetOptionValues("systemctl", "--type", "").Count);
        Assert.AreEqual(
            0,
            PosixCompletionCatalog.GetOptionValues("ls", "--color", "", "anything").Count);
        Assert.AreEqual(
            0,
            PosixCompletionCatalog.GetOptionValues("ls", "--unknown", "").Count);
        Assert.AreEqual(
            0,
            PosixCompletionCatalog.GetOptionValues("unknown", "--color", "").Count);
    }

    [TestMethod]
    public void PublicDescriptions_ResolveCatalogSourceIdOnly()
    {
        var candidate = PosixCompletionCatalog.GetCommands("ls").Single();
        Assert.IsNotNull(candidate.DescriptionSource);

        var source = candidate.DescriptionSource;
        var description = PosixCompletionCatalog.FindPublicDescription(source);

        Assert.IsNotNull(description);
        Assert.AreEqual(source, description.SourceId);
        Assert.AreEqual(candidate.Description, description.EnglishText);
        Assert.IsNull(PosixCompletionCatalog.FindPublicDescription(
            new PublicDescriptionSourceId("remote-private")));
    }

    [TestMethod]
    public void TokenFragments_RejectControlWhitespaceAndFormatCharacters()
    {
        string[] invalidTokens =
        [
            "\0",
            "\r",
            "\n",
            "\u001b",
            "\u0085",
            "a b",
            "a\tb",
            "a\u00a0b",
            "a\u200bb",
        ];

        foreach (var invalid in invalidTokens)
        {
            Assert.ThrowsExactly<ArgumentException>(
                () => PosixCompletionCatalog.GetCommands(invalid));
            Assert.ThrowsExactly<ArgumentException>(
                () => PosixCompletionCatalog.GetSubcommands(invalid, ""));
            Assert.ThrowsExactly<ArgumentException>(
                () => PosixCompletionCatalog.GetSubcommands("ls", invalid));
            Assert.ThrowsExactly<ArgumentException>(
                () => PosixCompletionCatalog.GetOptions(invalid, ""));
            Assert.ThrowsExactly<ArgumentException>(
                () => PosixCompletionCatalog.GetOptions("ls", invalid));
            Assert.ThrowsExactly<ArgumentException>(
                () => PosixCompletionCatalog.GetOptions("systemctl", "", invalid));
            Assert.ThrowsExactly<ArgumentException>(
                () => PosixCompletionCatalog.GetOptionValues(invalid, "--color", ""));
            Assert.ThrowsExactly<ArgumentException>(
                () => PosixCompletionCatalog.GetOptionValues("ls", invalid, ""));
            Assert.ThrowsExactly<ArgumentException>(
                () => PosixCompletionCatalog.GetOptionValues("ls", "--color", invalid));
            Assert.ThrowsExactly<ArgumentException>(
                () => PosixCompletionCatalog.GetOptionValues("systemctl", "--type", "", invalid));
        }

        Assert.ThrowsExactly<ArgumentNullException>(
            () => PosixCompletionCatalog.GetCommands(null!));
        Assert.ThrowsExactly<ArgumentException>(
            () => PosixCompletionCatalog.GetSubcommands("", ""));
        Assert.ThrowsExactly<ArgumentException>(
            () => PosixCompletionCatalog.GetOptions("systemctl", "", ""));
    }

    [TestMethod]
    public void Catalog_IsOfflineTraceableAndInsertable()
    {
        var candidates = EnumerateAllCandidates().ToArray();
        var sources = PosixCompletionCatalog.Sources.ToDictionary(
            source => source.Id,
            StringComparer.Ordinal);

        Assert.IsTrue(candidates.Length > 0);
        foreach (var candidate in candidates)
        {
            Assert.IsFalse(string.IsNullOrWhiteSpace(candidate.InsertText));
            Assert.IsFalse(string.IsNullOrWhiteSpace(candidate.DisplayText));
            Assert.IsFalse(string.IsNullOrWhiteSpace(candidate.Description));
            Assert.IsTrue(
                candidate.Description.All(character => character is >= ' ' and <= '~'),
                $"Description is not plain English ASCII: {candidate.Description}");
            Assert.IsFalse(candidate.InsertText.Any(char.IsControl));
            Assert.IsFalse(candidate.InsertText.Any(char.IsWhiteSpace));
            Assert.IsTrue(
                sources.TryGetValue(candidate.SourceId, out var source),
                $"Unknown source identifier: {candidate.SourceId}");
            Assert.IsFalse(string.IsNullOrWhiteSpace(source.Title));
            Assert.AreEqual(Uri.UriSchemeHttps, source.Url.Scheme);
        }
    }

    [TestMethod]
    public void PublicInlineDrafts_AllowOnlyPublicSubcommandsAndOptions()
    {
        foreach (var draft in new[]
                 {
                     "git s",
                     "git sta",
                     "git status",
                     "git status --sh",
                     "git --version",
                     "docker inspect",
                     "docker ps --fo",
                     "kubectl ge",
                     "systemctl status --no-p",
                     "ls -l",
                     "ip -4",
                     "journalctl -u",
                 })
        {
            Assert.IsTrue(
                PosixCompletionCatalog.IsPublicInlineCompletionDraft(draft),
                draft);
        }

        foreach (var draft in new[]
                 {
                     "git my-private-ref",
                     "git feature-branch",
                     "git 10.20.30.40",
                     "git --token-xmysecret",
                     "docker inspect my-container",
                     "docker inspect private-container",
                     "npm run build",
                     "kubectl get pods",
                     "git commit -m secret-message",
                     "git status --short secret",
                     "ls password",
                     "cat /home/private",
                     "echo $HOME",
                     "--password private",
                 })
        {
            Assert.IsFalse(
                PosixCompletionCatalog.IsPublicInlineCompletionDraft(draft),
                draft);
        }
    }

    private static IEnumerable<PosixCompletionCandidate> EnumerateAllCandidates()
    {
        foreach (var command in PosixCompletionCatalog.GetCommands(""))
        {
            yield return command;

            var subcommands = PosixCompletionCatalog.GetSubcommands(command.InsertText, "");
            foreach (var subcommand in subcommands)
            {
                yield return subcommand;
            }

            var scopes = new List<string?> { null };
            scopes.AddRange(subcommands.Select(subcommand => subcommand.InsertText));
            foreach (var scope in scopes)
            {
                foreach (var option in PosixCompletionCatalog.GetOptions(
                             command.InsertText,
                             "",
                             scope))
                {
                    yield return option;
                    foreach (var value in PosixCompletionCatalog.GetOptionValues(
                                 command.InsertText,
                                 option.InsertText,
                                 "",
                                 scope))
                    {
                        yield return value;
                    }
                }
            }
        }
    }
}
