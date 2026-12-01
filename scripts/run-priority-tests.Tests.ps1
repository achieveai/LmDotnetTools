#requires -Version 7.0
[CmdletBinding()]
param([switch]$MeasuredCorpusOnly)

$ErrorActionPreference = "Stop"
$runner = Join-Path $PSScriptRoot "run-priority-tests.ps1"
function Assert-True { param([bool]$Condition, [string]$Message) if (-not $Condition) { throw $Message } }
# The manifest gate fails closed on purpose, but a bare assertion message sends the contributor off to
# rediscover the drift by hand. The runner already computes every error; these two helpers put them in
# the CI log, grouped and with the next action, so a red check is self-service.
function Format-PolicyDrift {
    param($Plan)
    $errors = @($Plan.policyErrors)
    if ($errors.Count -eq 0) { return "policyStatus=$($Plan.policyStatus) with no reported errors." }
    $missing = @($errors | Where-Object { $_ -like "Missing declaration priority rule: *" })
    $changed = @($errors | Where-Object { $_ -like "Unmatched or changed declaration policy: *" })
    $other = @($errors | Where-Object { $_ -notlike "Missing declaration priority rule: *" -and $_ -notlike "Unmatched or changed declaration policy: *" })
    $lines = [System.Collections.Generic.List[string]]::new()
    $lines.Add("$($errors.Count) policy error(s): $($missing.Count) declaration(s) with no reviewed row, $($changed.Count) whose recorded identity no longer matches, $($other.Count) other.")
    foreach ($group in @(@("no reviewed row", $missing), @("identity changed", $changed), @("other", $other))) {
        if ($group[1].Count -eq 0) { continue }
        $byFile = $group[1] |
            ForEach-Object { ($_ -split ": ", 2)[1] } |
            ForEach-Object { if ($_ -match "\|([^|]+)\|") { $Matches[1] } else { $_ } } |
            Group-Object |
            Sort-Object Count -Descending
        $lines.Add("  $($group[0]), by surface:")
        foreach ($file in @($byFile | Select-Object -First 12)) { $lines.Add("    $($file.Count.ToString().PadLeft(5))  $($file.Name)") }
        if ($byFile.Count -gt 12) { $lines.Add("    ... and $($byFile.Count - 12) more surface(s)") }
    }
    $lines.Add("  Next: ./scripts/run-priority-tests.ps1 -RepositoryRoot . | ConvertFrom-Json | Select-Object -ExpandProperty policyErrors")
    $lines.Add("  lists every id. Add one reviewed row per declaration to scripts/test-priorities.ndjson using the")
    $lines.Add("  tiers and related-test placement in scripts/TEST-PRIORITIES.md. Counts are derived from the inventory.")
    return ($lines -join [Environment]::NewLine)
}
function Assert-Count {
    param([int]$Actual, [int]$Expected, [string]$What)
    Assert-True ($Actual -eq $Expected) "$What -- expected $Expected, manifest now has $Actual (delta $(if ($Actual -ge $Expected) { "+" })$($Actual - $Expected)). Review declaration changes against the frozen corpus; do not relabel coverage to satisfy a counter."
}

$reviewedRetiredMeasuredIds = @(
    # #828 replaces the timing family with an unmeasured causal scenario and removes host-path
    # helpers when loading through the gateway. These exact old identities alone may retire.
    "dotnet|tests/LmConfig.Tests/LmConfig.Tests.csproj|AchieveAi.LmDotnetTools.LmConfig.Tests.Services.OpenRouterModelServiceCacheTests.CacheLoadPerformance_CompletesUnder100Ms()",
    "dotnet|tests/LmStreaming.Sample.Tests/LmStreaming.Sample.Tests.csproj|LmStreaming.Sample.Tests.Services.Discovery.WorkspaceSubAgentLoaderTests.NormalizeBasePath_AlwaysEndsWithSeparator()",
    "dotnet|tests/LmStreaming.Sample.Tests/LmStreaming.Sample.Tests.csproj|LmStreaming.Sample.Tests.Services.Discovery.WorkspaceSubAgentLoaderTests.TryResolveContainedPath_AbsoluteUnderBase_Accepted()",
    "dotnet|tests/LmStreaming.Sample.Tests/LmStreaming.Sample.Tests.csproj|LmStreaming.Sample.Tests.Services.Discovery.WorkspaceSubAgentLoaderTests.TryResolveContainedPath_DotDotEscape_Rejected()",
    "dotnet|tests/LmStreaming.Sample.Tests/LmStreaming.Sample.Tests.csproj|LmStreaming.Sample.Tests.Services.Discovery.WorkspaceSubAgentLoaderTests.TryResolveContainedPath_EmptyInput_Rejected()",
    "dotnet|tests/LmStreaming.Sample.Tests/LmStreaming.Sample.Tests.csproj|LmStreaming.Sample.Tests.Services.Discovery.WorkspaceSubAgentLoaderTests.TryResolveContainedPath_RelativeUnderBase_Accepted()",
    "dotnet|tests/LmStreaming.Sample.Tests/LmStreaming.Sample.Tests.csproj|LmStreaming.Sample.Tests.Services.Discovery.WorkspaceSubAgentLoaderTests.TryResolveContainedPath_SiblingPrefixAttack_Rejected()",
    # #812 makes V1 require the schema the manifest needs, so schema 3 is known and "unknown version"
    # is no longer what this test pins. It is renamed for the mismatch it does pin.
    "dotnet|tests/LmMultiTurn.Tests/LmMultiTurn.Tests.csproj|LmMultiTurn.Tests.Compaction.CheckpointValidatorTests.V1_UnknownSchemaVersion_IsRejected()",
    # #792 replaces "a live CLI agent never scans the store" with "scans once per hydration" so a
    # recreate's stopped children stay listed. The old name now states a false rule, so it retires.
    "dotnet|tests/LmStreaming.Sample.Tests/LmStreaming.Sample.Tests.csproj|LmStreaming.Sample.Tests.Services.AgentHierarchyServiceTests.BuildAsync_ForALiveNonMultiTurnAgentLoop_NeverCallsListThreadsAsync()",
    # The Copilot WebSocket transport stops auto-chaining previous_response_id: the agent already
    # resends the full history, so chaining billed every earlier reply again as uncached input.
    # Both old names now state a removed behaviour, so they retire.
    "dotnet|tests/GithubCopilotProvider.Tests/AchieveAi.LmDotnetTools.GithubCopilotProvider.Tests.csproj|AchieveAi.LmDotnetTools.GithubCopilotProvider.Tests.Agents.CopilotResponsesWebSocketClientTests.Chains_previous_response_id_across_turns()",
    "dotnet|tests/GithubCopilotProvider.Tests/AchieveAi.LmDotnetTools.GithubCopilotProvider.Tests.csproj|AchieveAi.LmDotnetTools.GithubCopilotProvider.Tests.Agents.CopilotResponsesWebSocketClientRetryTests.Truncated_turn_does_not_advance_previous_response_id()",
    # The review-daemon workflow (995a87828, d5ba111c5) replaces the fixed-stage daemon pipeline with
    # authored review workflows and deletes these tests together with the stages they covered.
    "dotnet|tests/CodeReviewDaemon.Sample.Tests/CodeReviewDaemon.Sample.Tests.csproj|CodeReviewDaemon.Sample.Tests.Agents.DeveloperIdentitySlugParityTests.The_copied_slug_function_still_agrees_with_the_original_it_was_taken_from(string?)",
    "dotnet|tests/CodeReviewDaemon.Sample.Tests/CodeReviewDaemon.Sample.Tests.csproj|CodeReviewDaemon.Sample.Tests.Agents.KnowledgeDigestTests.DeduplicateBeforeSelect_SurfacesKnowledgeThatRepeatedRecordsWouldHaveCrowdedOut()",
    "dotnet|tests/CodeReviewDaemon.Sample.Tests/CodeReviewDaemon.Sample.Tests.csproj|CodeReviewDaemon.Sample.Tests.Agents.KnowledgeDigestTests.Deduplicate_AStoreWithoutRepeatsIsHandedBackUntouched()",
    "dotnet|tests/CodeReviewDaemon.Sample.Tests/CodeReviewDaemon.Sample.Tests.csproj|CodeReviewDaemon.Sample.Tests.Agents.KnowledgeDigestTests.Deduplicate_KeepsTheNewestRecordAndReportsConflictingCopiesAsATornIndex()",
    "dotnet|tests/CodeReviewDaemon.Sample.Tests/CodeReviewDaemon.Sample.Tests.csproj|CodeReviewDaemon.Sample.Tests.Agents.KnowledgeDigestTests.Deduplicate_KeysOnTheResolvedPathSoASpelledDetourIsStillTheSameEntry()",
    "dotnet|tests/CodeReviewDaemon.Sample.Tests/CodeReviewDaemon.Sample.Tests.csproj|CodeReviewDaemon.Sample.Tests.Agents.KnowledgeDigestTests.DescribePaths_BoundsTheModelAuthoredPathListAndSaysHowManyItLeftOut()",
    "dotnet|tests/CodeReviewDaemon.Sample.Tests/CodeReviewDaemon.Sample.Tests.csproj|CodeReviewDaemon.Sample.Tests.Agents.KnowledgeDigestTests.DescribePaths_FirstPathAloneOverBudget_StillReportsWithinTheBudget()",
    "dotnet|tests/CodeReviewDaemon.Sample.Tests/CodeReviewDaemon.Sample.Tests.csproj|CodeReviewDaemon.Sample.Tests.Agents.KnowledgeDigestTests.DescribePaths_OversizedPathDoesNotSuppressTheNamesOfTheOthers()",
    "dotnet|tests/CodeReviewDaemon.Sample.Tests/CodeReviewDaemon.Sample.Tests.csproj|CodeReviewDaemon.Sample.Tests.Agents.KnowledgeDigestTests.DescribePaths_UnderBudget_ListsEveryPathAndAddsNoSuffix()",
    "dotnet|tests/CodeReviewDaemon.Sample.Tests/CodeReviewDaemon.Sample.Tests.csproj|CodeReviewDaemon.Sample.Tests.Agents.KnowledgeDigestTests.ExtractChangedPaths_DropsAHalvedDiffHeaderRatherThanRankingAgainstIt()",
    "dotnet|tests/CodeReviewDaemon.Sample.Tests/CodeReviewDaemon.Sample.Tests.csproj|CodeReviewDaemon.Sample.Tests.Agents.KnowledgeDigestTests.ExtractChangedPaths_NoHeaders_ReturnsEmpty(string?)",
    "dotnet|tests/CodeReviewDaemon.Sample.Tests/CodeReviewDaemon.Sample.Tests.csproj|CodeReviewDaemon.Sample.Tests.Agents.KnowledgeDigestTests.ExtractChangedPaths_ReadsAQuotedRenameAsBothPaths()",
    "dotnet|tests/CodeReviewDaemon.Sample.Tests/CodeReviewDaemon.Sample.Tests.csproj|CodeReviewDaemon.Sample.Tests.Agents.KnowledgeDigestTests.ExtractChangedPaths_ReadsBothSidesOfDiffGitHeaders()",
    "dotnet|tests/CodeReviewDaemon.Sample.Tests/CodeReviewDaemon.Sample.Tests.csproj|CodeReviewDaemon.Sample.Tests.Agents.KnowledgeDigestTests.ExtractChangedPaths_ReadsGitsQuotedHeaderForm()",
    "dotnet|tests/CodeReviewDaemon.Sample.Tests/CodeReviewDaemon.Sample.Tests.csproj|CodeReviewDaemon.Sample.Tests.Agents.KnowledgeDigestTests.ExtractChangedPaths_RenameReportsBothOldAndNewPath()",
    "dotnet|tests/CodeReviewDaemon.Sample.Tests/CodeReviewDaemon.Sample.Tests.csproj|CodeReviewDaemon.Sample.Tests.Agents.KnowledgeDigestTests.ParseChangedPaths_AListingOfNothingButASpaceNamedFileIsThatFile(string)",
    "dotnet|tests/CodeReviewDaemon.Sample.Tests/CodeReviewDaemon.Sample.Tests.csproj|CodeReviewDaemon.Sample.Tests.Agents.KnowledgeDigestTests.ParseChangedPaths_Blank_ReturnsEmpty(string?)",
    "dotnet|tests/CodeReviewDaemon.Sample.Tests/CodeReviewDaemon.Sample.Tests.csproj|CodeReviewDaemon.Sample.Tests.Agents.KnowledgeDigestTests.ParseChangedPaths_DropsARecordTheCapHalvedRatherThanRankingAgainstIt()",
    "dotnet|tests/CodeReviewDaemon.Sample.Tests/CodeReviewDaemon.Sample.Tests.csproj|CodeReviewDaemon.Sample.Tests.Agents.KnowledgeDigestTests.ParseChangedPaths_DropsTheTruncationMarkerRatherThanRankingAgainstIt()",
    "dotnet|tests/CodeReviewDaemon.Sample.Tests/CodeReviewDaemon.Sample.Tests.csproj|CodeReviewDaemon.Sample.Tests.Agents.KnowledgeDigestTests.ParseChangedPaths_KeepsLeadingAndTrailingSpacesThatArePartOfTheFilename()",
    "dotnet|tests/CodeReviewDaemon.Sample.Tests/CodeReviewDaemon.Sample.Tests.csproj|CodeReviewDaemon.Sample.Tests.Agents.KnowledgeDigestTests.ParseChangedPaths_KeepsTheRecordBeforeAMarkerTheListingCapPlacedOnALineBoundary()",
    "dotnet|tests/CodeReviewDaemon.Sample.Tests/CodeReviewDaemon.Sample.Tests.csproj|CodeReviewDaemon.Sample.Tests.Agents.KnowledgeDigestTests.ParseChangedPaths_ReadsOnePathPerLineAndDeduplicates()",
    "dotnet|tests/CodeReviewDaemon.Sample.Tests/CodeReviewDaemon.Sample.Tests.csproj|CodeReviewDaemon.Sample.Tests.Agents.KnowledgeDigestTests.ParseChangedPaths_ReportsTruncationSoTheCallerCanStillReachTheDiffHeaders()",
    "dotnet|tests/CodeReviewDaemon.Sample.Tests/CodeReviewDaemon.Sample.Tests.csproj|CodeReviewDaemon.Sample.Tests.Agents.KnowledgeDigestTests.ParseChangedPaths_UnquotesGitsQuotedForm()",
    "dotnet|tests/CodeReviewDaemon.Sample.Tests/CodeReviewDaemon.Sample.Tests.csproj|CodeReviewDaemon.Sample.Tests.Agents.KnowledgeDigestTests.ParseChangedPaths_UntruncatedListing_ReportsNoTruncationAndKeepsEveryRecord()",
    "dotnet|tests/CodeReviewDaemon.Sample.Tests/CodeReviewDaemon.Sample.Tests.csproj|CodeReviewDaemon.Sample.Tests.Agents.KnowledgeDigestTests.ParseChangedPaths_WhitespaceOnlyLineIsTheFilenameItIsNotEmptiness()",
    "dotnet|tests/CodeReviewDaemon.Sample.Tests/CodeReviewDaemon.Sample.Tests.csproj|CodeReviewDaemon.Sample.Tests.Agents.KnowledgeDigestTests.PartitionBeforeSelect_SurfacesKnowledgeThatEscapingEntriesWouldHaveCrowdedOut()",
    "dotnet|tests/CodeReviewDaemon.Sample.Tests/CodeReviewDaemon.Sample.Tests.csproj|CodeReviewDaemon.Sample.Tests.Agents.KnowledgeDigestTests.PartitionByContainment_NoEscapes_KeepsEveryEntryAndRefusesNothing()",
    "dotnet|tests/CodeReviewDaemon.Sample.Tests/CodeReviewDaemon.Sample.Tests.csproj|CodeReviewDaemon.Sample.Tests.Agents.KnowledgeDigestTests.PartitionByContainment_SeparatesUsableEntriesFromEscapingOnes()",
    "dotnet|tests/CodeReviewDaemon.Sample.Tests/CodeReviewDaemon.Sample.Tests.csproj|CodeReviewDaemon.Sample.Tests.Agents.KnowledgeDigestTests.RenderTableOfContents_ATableWithoutRepeatsKeepsEveryLine()",
    "dotnet|tests/CodeReviewDaemon.Sample.Tests/CodeReviewDaemon.Sample.Tests.csproj|CodeReviewDaemon.Sample.Tests.Agents.KnowledgeDigestTests.RenderTableOfContents_AcceptsAContainedLinkCarryingATitle(string)",
    "dotnet|tests/CodeReviewDaemon.Sample.Tests/CodeReviewDaemon.Sample.Tests.csproj|CodeReviewDaemon.Sample.Tests.Agents.KnowledgeDigestTests.RenderTableOfContents_Blank_ReturnsEmptySoTheCallerLeavesInputUntouched(string?)",
    "dotnet|tests/CodeReviewDaemon.Sample.Tests/CodeReviewDaemon.Sample.Tests.csproj|CodeReviewDaemon.Sample.Tests.Agents.KnowledgeDigestTests.RenderTableOfContents_BudgetTooSmallForEvenTheHeader_EmitsNothingRatherThanOverrun()",
    "dotnet|tests/CodeReviewDaemon.Sample.Tests/CodeReviewDaemon.Sample.Tests.csproj|CodeReviewDaemon.Sample.Tests.Agents.KnowledgeDigestTests.RenderTableOfContents_ChecksEveryLinkOnALineNotOnlyTheLast()",
    "dotnet|tests/CodeReviewDaemon.Sample.Tests/CodeReviewDaemon.Sample.Tests.csproj|CodeReviewDaemon.Sample.Tests.Agents.KnowledgeDigestTests.RenderTableOfContents_CollapsesALineOnlyWhenEveryFileItNamesIsAlreadyListed()",
    "dotnet|tests/CodeReviewDaemon.Sample.Tests/CodeReviewDaemon.Sample.Tests.csproj|CodeReviewDaemon.Sample.Tests.Agents.KnowledgeDigestTests.RenderTableOfContents_ContainedLinksAreNotRefused()",
    "dotnet|tests/CodeReviewDaemon.Sample.Tests/CodeReviewDaemon.Sample.Tests.csproj|CodeReviewDaemon.Sample.Tests.Agents.KnowledgeDigestTests.RenderTableOfContents_CutsBetweenEntriesNeverMidLink()",
    "dotnet|tests/CodeReviewDaemon.Sample.Tests/CodeReviewDaemon.Sample.Tests.csproj|CodeReviewDaemon.Sample.Tests.Agents.KnowledgeDigestTests.RenderTableOfContents_DoesNotMisattributeALinkWhenAMultiLinkLineCannotFit()",
    "dotnet|tests/CodeReviewDaemon.Sample.Tests/CodeReviewDaemon.Sample.Tests.csproj|CodeReviewDaemon.Sample.Tests.Agents.KnowledgeDigestTests.RenderTableOfContents_DoesNotRewriteAProseLineIntoAnEntryToMakeItFit()",
    "dotnet|tests/CodeReviewDaemon.Sample.Tests/CodeReviewDaemon.Sample.Tests.csproj|CodeReviewDaemon.Sample.Tests.Agents.KnowledgeDigestTests.RenderTableOfContents_EndsADestinationWhereCommonMarkEndsIt(string,string)",
    "dotnet|tests/CodeReviewDaemon.Sample.Tests/CodeReviewDaemon.Sample.Tests.csproj|CodeReviewDaemon.Sample.Tests.Agents.KnowledgeDigestTests.RenderTableOfContents_EntryWithAnOversizedLinkDoesNotSuppressTheEntriesAfterIt()",
    "dotnet|tests/CodeReviewDaemon.Sample.Tests/CodeReviewDaemon.Sample.Tests.csproj|CodeReviewDaemon.Sample.Tests.Agents.KnowledgeDigestTests.RenderTableOfContents_HonoursTheSameBudgetAsTheRankedDigest()",
    "dotnet|tests/CodeReviewDaemon.Sample.Tests/CodeReviewDaemon.Sample.Tests.csproj|CodeReviewDaemon.Sample.Tests.Agents.KnowledgeDigestTests.RenderTableOfContents_KeepsAContainedLinkInsideABlockContainer()",
    "dotnet|tests/CodeReviewDaemon.Sample.Tests/CodeReviewDaemon.Sample.Tests.csproj|CodeReviewDaemon.Sample.Tests.Agents.KnowledgeDigestTests.RenderTableOfContents_KeepsADistinctLinkOnALineWhoseFirstLinkIsARepeat()",
    "dotnet|tests/CodeReviewDaemon.Sample.Tests/CodeReviewDaemon.Sample.Tests.csproj|CodeReviewDaemon.Sample.Tests.Agents.KnowledgeDigestTests.RenderTableOfContents_KeepsAnAngleDelimitedDestinationThatIsContained()",
    "dotnet|tests/CodeReviewDaemon.Sample.Tests/CodeReviewDaemon.Sample.Tests.csproj|CodeReviewDaemon.Sample.Tests.Agents.KnowledgeDigestTests.RenderTableOfContents_KeepsAnEntryWhoseBracketsBalanceOnItsOwnLine(string)",
    "dotnet|tests/CodeReviewDaemon.Sample.Tests/CodeReviewDaemon.Sample.Tests.csproj|CodeReviewDaemon.Sample.Tests.Agents.KnowledgeDigestTests.RenderTableOfContents_KeepsTheFootersPromiseWhenItTruncates()",
    "dotnet|tests/CodeReviewDaemon.Sample.Tests/CodeReviewDaemon.Sample.Tests.csproj|CodeReviewDaemon.Sample.Tests.Agents.KnowledgeDigestTests.RenderTableOfContents_ListsARepeatedEntryOnceAndDoesNotPromiseItAgain()",
    "dotnet|tests/CodeReviewDaemon.Sample.Tests/CodeReviewDaemon.Sample.Tests.csproj|CodeReviewDaemon.Sample.Tests.Agents.KnowledgeDigestTests.RenderTableOfContents_MarksEveryFileAListedLineNamesNotOnlyTheFirst()",
    "dotnet|tests/CodeReviewDaemon.Sample.Tests/CodeReviewDaemon.Sample.Tests.csproj|CodeReviewDaemon.Sample.Tests.Agents.KnowledgeDigestTests.RenderTableOfContents_MultiLinkCutNeverEmitsADestinationThatAppearsNowhereInTheInput()",
    "dotnet|tests/CodeReviewDaemon.Sample.Tests/CodeReviewDaemon.Sample.Tests.csproj|CodeReviewDaemon.Sample.Tests.Agents.KnowledgeDigestTests.RenderTableOfContents_OversizedLinkDropsTheLineRatherThanBreakingIt()",
    "dotnet|tests/CodeReviewDaemon.Sample.Tests/CodeReviewDaemon.Sample.Tests.csproj|CodeReviewDaemon.Sample.Tests.Agents.KnowledgeDigestTests.RenderTableOfContents_OversizedProseLineDoesNotSuppressTheEntriesAfterIt()",
    "dotnet|tests/CodeReviewDaemon.Sample.Tests/CodeReviewDaemon.Sample.Tests.csproj|CodeReviewDaemon.Sample.Tests.Agents.KnowledgeDigestTests.RenderTableOfContents_OversizedSingleEntryIsStillBounded()",
    "dotnet|tests/CodeReviewDaemon.Sample.Tests/CodeReviewDaemon.Sample.Tests.csproj|CodeReviewDaemon.Sample.Tests.Agents.KnowledgeDigestTests.RenderTableOfContents_OversizedSingleEntryKeepsItsLinkOpenable()",
    "dotnet|tests/CodeReviewDaemon.Sample.Tests/CodeReviewDaemon.Sample.Tests.csproj|CodeReviewDaemon.Sample.Tests.Agents.KnowledgeDigestTests.RenderTableOfContents_RefusalIsNotCountedAsBudgetDrop()",
    "dotnet|tests/CodeReviewDaemon.Sample.Tests/CodeReviewDaemon.Sample.Tests.csproj|CodeReviewDaemon.Sample.Tests.Agents.KnowledgeDigestTests.RenderTableOfContents_RefusesABareDestinationFollowedByASecondLink()",
    "dotnet|tests/CodeReviewDaemon.Sample.Tests/CodeReviewDaemon.Sample.Tests.csproj|CodeReviewDaemon.Sample.Tests.Agents.KnowledgeDigestTests.RenderTableOfContents_RefusesADestinationCarryingANestedLink()",
    "dotnet|tests/CodeReviewDaemon.Sample.Tests/CodeReviewDaemon.Sample.Tests.csproj|CodeReviewDaemon.Sample.Tests.Agents.KnowledgeDigestTests.RenderTableOfContents_RefusesADestinationSpelledWithANamedCharacterReference()",
    "dotnet|tests/CodeReviewDaemon.Sample.Tests/CodeReviewDaemon.Sample.Tests.csproj|CodeReviewDaemon.Sample.Tests.Agents.KnowledgeDigestTests.RenderTableOfContents_RefusesADestinationThatOnlyEscapesOnceCharacterReferencesAreDecoded()",
    "dotnet|tests/CodeReviewDaemon.Sample.Tests/CodeReviewDaemon.Sample.Tests.csproj|CodeReviewDaemon.Sample.Tests.Agents.KnowledgeDigestTests.RenderTableOfContents_RefusesALineWhoseAngleDestinationDoesNotCloseItsLink()",
    "dotnet|tests/CodeReviewDaemon.Sample.Tests/CodeReviewDaemon.Sample.Tests.csproj|CodeReviewDaemon.Sample.Tests.Agents.KnowledgeDigestTests.RenderTableOfContents_RefusesALineWhoseContainedDestinationIsNeverClosed()",
    "dotnet|tests/CodeReviewDaemon.Sample.Tests/CodeReviewDaemon.Sample.Tests.csproj|CodeReviewDaemon.Sample.Tests.Agents.KnowledgeDigestTests.RenderTableOfContents_RefusesALineWhoseDestinationIsNeverClosed()",
    "dotnet|tests/CodeReviewDaemon.Sample.Tests/CodeReviewDaemon.Sample.Tests.csproj|CodeReviewDaemon.Sample.Tests.Agents.KnowledgeDigestTests.RenderTableOfContents_RefusesALinkThatIsNotARelativePathAtAll(string)",
    "dotnet|tests/CodeReviewDaemon.Sample.Tests/CodeReviewDaemon.Sample.Tests.csproj|CodeReviewDaemon.Sample.Tests.Agents.KnowledgeDigestTests.RenderTableOfContents_RefusesAReferenceDefinitionInsideABlockContainer(string)",
    "dotnet|tests/CodeReviewDaemon.Sample.Tests/CodeReviewDaemon.Sample.Tests.csproj|CodeReviewDaemon.Sample.Tests.Agents.KnowledgeDigestTests.RenderTableOfContents_RefusesAReferenceDefinitionWhoseLabelEscapesItsBracket()",
    "dotnet|tests/CodeReviewDaemon.Sample.Tests/CodeReviewDaemon.Sample.Tests.csproj|CodeReviewDaemon.Sample.Tests.Agents.KnowledgeDigestTests.RenderTableOfContents_RefusesAReferenceDefinitionWhoseLabelSpansTwoLines()",
    "dotnet|tests/CodeReviewDaemon.Sample.Tests/CodeReviewDaemon.Sample.Tests.csproj|CodeReviewDaemon.Sample.Tests.Agents.KnowledgeDigestTests.RenderTableOfContents_RefusesAReferenceStyleLinkAndItsDefinition()",
    "dotnet|tests/CodeReviewDaemon.Sample.Tests/CodeReviewDaemon.Sample.Tests.csproj|CodeReviewDaemon.Sample.Tests.Agents.KnowledgeDigestTests.RenderTableOfContents_RefusesAnAngleBracketLinkThatEscapesTheKnowledgeBase(string)",
    "dotnet|tests/CodeReviewDaemon.Sample.Tests/CodeReviewDaemon.Sample.Tests.csproj|CodeReviewDaemon.Sample.Tests.Agents.KnowledgeDigestTests.RenderTableOfContents_RefusesAnEscapingLinkOnALineThatIsNotOurOwnEntryShape(string)",
    "dotnet|tests/CodeReviewDaemon.Sample.Tests/CodeReviewDaemon.Sample.Tests.csproj|CodeReviewDaemon.Sample.Tests.Agents.KnowledgeDigestTests.RenderTableOfContents_RefusesLinksThatEscapeTheKnowledgeBase(string)",
    "dotnet|tests/CodeReviewDaemon.Sample.Tests/CodeReviewDaemon.Sample.Tests.csproj|CodeReviewDaemon.Sample.Tests.Agents.KnowledgeDigestTests.RenderTableOfContents_RefusesPlainRelativeTraversalOnANonFinalLink()",
    "dotnet|tests/CodeReviewDaemon.Sample.Tests/CodeReviewDaemon.Sample.Tests.csproj|CodeReviewDaemon.Sample.Tests.Agents.KnowledgeDigestTests.RenderTableOfContents_RefusingANonEntryLineLeavesTheEntryCountsAlone()",
    "dotnet|tests/CodeReviewDaemon.Sample.Tests/CodeReviewDaemon.Sample.Tests.csproj|CodeReviewDaemon.Sample.Tests.Agents.KnowledgeDigestTests.RenderTableOfContents_ReportsRefusedLinksSoTheyReachTheSameWarning()",
    "dotnet|tests/CodeReviewDaemon.Sample.Tests/CodeReviewDaemon.Sample.Tests.csproj|CodeReviewDaemon.Sample.Tests.Agents.KnowledgeDigestTests.RenderTableOfContents_ReportsTheNormalizedDestinationItRefused()",
    "dotnet|tests/CodeReviewDaemon.Sample.Tests/CodeReviewDaemon.Sample.Tests.csproj|CodeReviewDaemon.Sample.Tests.Agents.KnowledgeDigestTests.RenderTableOfContents_ReportsWhatItListedNotWhatItRead()",
    "dotnet|tests/CodeReviewDaemon.Sample.Tests/CodeReviewDaemon.Sample.Tests.csproj|CodeReviewDaemon.Sample.Tests.Agents.KnowledgeDigestTests.RenderTableOfContents_SingleLinkCutNeverEmitsADestinationThatAppearsNowhereInTheInput()",
    "dotnet|tests/CodeReviewDaemon.Sample.Tests/CodeReviewDaemon.Sample.Tests.csproj|CodeReviewDaemon.Sample.Tests.Agents.KnowledgeDigestTests.RenderTableOfContents_SkippedLineIsCountedAsDroppedAndAdmitsTheCut()",
    "dotnet|tests/CodeReviewDaemon.Sample.Tests/CodeReviewDaemon.Sample.Tests.csproj|CodeReviewDaemon.Sample.Tests.Agents.KnowledgeDigestTests.RenderTableOfContents_StillRefusesATitledLinkThatEscapesContainment()",
    "dotnet|tests/CodeReviewDaemon.Sample.Tests/CodeReviewDaemon.Sample.Tests.csproj|CodeReviewDaemon.Sample.Tests.Agents.KnowledgeDigestTests.RenderTableOfContents_StillRefusesAnUnterminatedTitle(string)",
    "dotnet|tests/CodeReviewDaemon.Sample.Tests/CodeReviewDaemon.Sample.Tests.csproj|CodeReviewDaemon.Sample.Tests.Agents.KnowledgeDigestTests.RenderTableOfContents_TwoSafeLinksOnOneLineAreBothKept()",
    "dotnet|tests/CodeReviewDaemon.Sample.Tests/CodeReviewDaemon.Sample.Tests.csproj|CodeReviewDaemon.Sample.Tests.Agents.KnowledgeDigestTests.RenderTableOfContents_UnderBudget_ListsEverythingAndPromisesNothingMore()",
    "dotnet|tests/CodeReviewDaemon.Sample.Tests/CodeReviewDaemon.Sample.Tests.csproj|CodeReviewDaemon.Sample.Tests.Agents.KnowledgeDigestTests.RenderTableOfContents_UnderBudget_ReportsNoTruncation()",
    "dotnet|tests/CodeReviewDaemon.Sample.Tests/CodeReviewDaemon.Sample.Tests.csproj|CodeReviewDaemon.Sample.Tests.Agents.KnowledgeDigestTests.RenderTableOfContents_UsesTheCanonicalHeadingAndTheTocsAbsolutePath()",
    "dotnet|tests/CodeReviewDaemon.Sample.Tests/CodeReviewDaemon.Sample.Tests.csproj|CodeReviewDaemon.Sample.Tests.Agents.KnowledgeDigestTests.RenderTableOfContents_WithNoRecognisableEntriesIsStillBounded()",
    "dotnet|tests/CodeReviewDaemon.Sample.Tests/CodeReviewDaemon.Sample.Tests.csproj|CodeReviewDaemon.Sample.Tests.Agents.KnowledgeDigestTests.RenderTableOfContents_WithNoRecognisableEntriesReportsThatItTruncated()",
    "dotnet|tests/CodeReviewDaemon.Sample.Tests/CodeReviewDaemon.Sample.Tests.csproj|CodeReviewDaemon.Sample.Tests.Agents.KnowledgeDigestTests.Render_BudgetTooSmallForEvenTheHeader_EmitsNothingRatherThanOverrun()",
    "dotnet|tests/CodeReviewDaemon.Sample.Tests/CodeReviewDaemon.Sample.Tests.csproj|CodeReviewDaemon.Sample.Tests.Agents.KnowledgeDigestTests.Render_CarriesOmittedCountFromRankingIntoTheFooter()",
    "dotnet|tests/CodeReviewDaemon.Sample.Tests/CodeReviewDaemon.Sample.Tests.csproj|CodeReviewDaemon.Sample.Tests.Agents.KnowledgeDigestTests.Render_ClearsAScopeThatCarriesAnEscapingLink()",
    "dotnet|tests/CodeReviewDaemon.Sample.Tests/CodeReviewDaemon.Sample.Tests.csproj|CodeReviewDaemon.Sample.Tests.Agents.KnowledgeDigestTests.Render_ClearsATitleThatCarriesAReferenceStyleLinkAndItsDefinition()",
    "dotnet|tests/CodeReviewDaemon.Sample.Tests/CodeReviewDaemon.Sample.Tests.csproj|CodeReviewDaemon.Sample.Tests.Agents.KnowledgeDigestTests.Render_ClearsATitleThatCarriesAnEscapingLink(string)",
    "dotnet|tests/CodeReviewDaemon.Sample.Tests/CodeReviewDaemon.Sample.Tests.csproj|CodeReviewDaemon.Sample.Tests.Agents.KnowledgeDigestTests.Render_ClearsATitleWhoseDestinationIsSpelledWithANamedCharacterReference()",
    "dotnet|tests/CodeReviewDaemon.Sample.Tests/CodeReviewDaemon.Sample.Tests.csproj|CodeReviewDaemon.Sample.Tests.Agents.KnowledgeDigestTests.Render_ClearsATitleWhoseLinkDestinationIsNeverClosed()",
    "dotnet|tests/CodeReviewDaemon.Sample.Tests/CodeReviewDaemon.Sample.Tests.csproj|CodeReviewDaemon.Sample.Tests.Agents.KnowledgeDigestTests.Render_ClearsATitleWhoseReferenceLabelEscapesItsBracket()",
    "dotnet|tests/CodeReviewDaemon.Sample.Tests/CodeReviewDaemon.Sample.Tests.csproj|CodeReviewDaemon.Sample.Tests.Agents.KnowledgeDigestTests.Render_ClearsATitleWhoseReferenceLabelSpansTwoLines()",
    "dotnet|tests/CodeReviewDaemon.Sample.Tests/CodeReviewDaemon.Sample.Tests.csproj|CodeReviewDaemon.Sample.Tests.Agents.KnowledgeDigestTests.Render_ContainsALeadingSlashRatherThanReadingItAsAnAbsolutePath()",
    "dotnet|tests/CodeReviewDaemon.Sample.Tests/CodeReviewDaemon.Sample.Tests.csproj|CodeReviewDaemon.Sample.Tests.Agents.KnowledgeDigestTests.Render_DropsOnlyTheTagThatCarriesAnEscapingLinkAndKeepsTheRest()",
    "dotnet|tests/CodeReviewDaemon.Sample.Tests/CodeReviewDaemon.Sample.Tests.csproj|CodeReviewDaemon.Sample.Tests.Agents.KnowledgeDigestTests.Render_EmitsExactAbsolutePathsAndForbidsGrep()",
    "dotnet|tests/CodeReviewDaemon.Sample.Tests/CodeReviewDaemon.Sample.Tests.csproj|CodeReviewDaemon.Sample.Tests.Agents.KnowledgeDigestTests.Render_FooterIsInsideTheBudgetNotAddedAfterIt()",
    "dotnet|tests/CodeReviewDaemon.Sample.Tests/CodeReviewDaemon.Sample.Tests.csproj|CodeReviewDaemon.Sample.Tests.Agents.KnowledgeDigestTests.Render_KeepsATitleWhoseTextMerelyContainsAnAmpersand()",
    "dotnet|tests/CodeReviewDaemon.Sample.Tests/CodeReviewDaemon.Sample.Tests.csproj|CodeReviewDaemon.Sample.Tests.Agents.KnowledgeDigestTests.Render_KeepsAnEntryWhoseDotDotStaysInsideTheRoot()",
    "dotnet|tests/CodeReviewDaemon.Sample.Tests/CodeReviewDaemon.Sample.Tests.csproj|CodeReviewDaemon.Sample.Tests.Agents.KnowledgeDigestTests.Render_KeepsAnEntryWhoseTitleCarriesAContainedLink()",
    "dotnet|tests/CodeReviewDaemon.Sample.Tests/CodeReviewDaemon.Sample.Tests.csproj|CodeReviewDaemon.Sample.Tests.Agents.KnowledgeDigestTests.Render_KeepsAnEntryWhoseTitleLinksToASiblingDocAndClearsOnlyTheTitle()",
    "dotnet|tests/CodeReviewDaemon.Sample.Tests/CodeReviewDaemon.Sample.Tests.csproj|CodeReviewDaemon.Sample.Tests.Agents.KnowledgeDigestTests.Render_LeavesACleanEntryOutOfTheNeutralizedList()",
    "dotnet|tests/CodeReviewDaemon.Sample.Tests/CodeReviewDaemon.Sample.Tests.csproj|CodeReviewDaemon.Sample.Tests.Agents.KnowledgeDigestTests.Render_NeutralizedIsNotASubsetOfRendered_WhenTheBudgetCutsTheCleanedEntry()",
    "dotnet|tests/CodeReviewDaemon.Sample.Tests/CodeReviewDaemon.Sample.Tests.csproj|CodeReviewDaemon.Sample.Tests.Agents.KnowledgeDigestTests.Render_NoEntries_ReportsNothingAsRendered()",
    "dotnet|tests/CodeReviewDaemon.Sample.Tests/CodeReviewDaemon.Sample.Tests.csproj|CodeReviewDaemon.Sample.Tests.Agents.KnowledgeDigestTests.Render_NoEntries_ReturnsEmptySoTheCallerLeavesInputUntouched()",
    "dotnet|tests/CodeReviewDaemon.Sample.Tests/CodeReviewDaemon.Sample.Tests.csproj|CodeReviewDaemon.Sample.Tests.Agents.KnowledgeDigestTests.Render_OverBudget_TruncatesAndReportsHowManyWereNotListed()",
    "dotnet|tests/CodeReviewDaemon.Sample.Tests/CodeReviewDaemon.Sample.Tests.csproj|CodeReviewDaemon.Sample.Tests.Agents.KnowledgeDigestTests.Render_OversizedFirstTitleStillRespectsTheBudget()",
    "dotnet|tests/CodeReviewDaemon.Sample.Tests/CodeReviewDaemon.Sample.Tests.csproj|CodeReviewDaemon.Sample.Tests.Agents.KnowledgeDigestTests.Render_OversizedPathDropsTheEntryRatherThanTruncatingIt()",
    "dotnet|tests/CodeReviewDaemon.Sample.Tests/CodeReviewDaemon.Sample.Tests.csproj|CodeReviewDaemon.Sample.Tests.Agents.KnowledgeDigestTests.Render_OversizedTagsAndScopeStillRespectTheBudget()",
    "dotnet|tests/CodeReviewDaemon.Sample.Tests/CodeReviewDaemon.Sample.Tests.csproj|CodeReviewDaemon.Sample.Tests.Agents.KnowledgeDigestTests.Render_RejectedEntriesDoNotCountTowardTheFootersPromiseOfMoreEntries()",
    "dotnet|tests/CodeReviewDaemon.Sample.Tests/CodeReviewDaemon.Sample.Tests.csproj|CodeReviewDaemon.Sample.Tests.Agents.KnowledgeDigestTests.Render_RejectedEntryPastTheBudgetIsStillKeptOutOfTheFootersCount()",
    "dotnet|tests/CodeReviewDaemon.Sample.Tests/CodeReviewDaemon.Sample.Tests.csproj|CodeReviewDaemon.Sample.Tests.Agents.KnowledgeDigestTests.Render_RejectsAnEntryThatNamesNoFileAtAll()",
    "dotnet|tests/CodeReviewDaemon.Sample.Tests/CodeReviewDaemon.Sample.Tests.csproj|CodeReviewDaemon.Sample.Tests.Agents.KnowledgeDigestTests.Render_RejectsAnEntryWhosePathLeavesTheKnowledgeBaseRoot(string)",
    "dotnet|tests/CodeReviewDaemon.Sample.Tests/CodeReviewDaemon.Sample.Tests.csproj|CodeReviewDaemon.Sample.Tests.Agents.KnowledgeDigestTests.Render_ReportsExactlyTheEntriesItPutInTheBlock()",
    "dotnet|tests/CodeReviewDaemon.Sample.Tests/CodeReviewDaemon.Sample.Tests.csproj|CodeReviewDaemon.Sample.Tests.Agents.KnowledgeDigestTests.Render_SkippedOversizedEntryIsCountedAsMissingRatherThanRendered()",
    "dotnet|tests/CodeReviewDaemon.Sample.Tests/CodeReviewDaemon.Sample.Tests.csproj|CodeReviewDaemon.Sample.Tests.Agents.KnowledgeDigestTests.Render_TellsTheAgentToHandPathsToSubAgents()",
    "dotnet|tests/CodeReviewDaemon.Sample.Tests/CodeReviewDaemon.Sample.Tests.csproj|CodeReviewDaemon.Sample.Tests.Agents.KnowledgeDigestTests.Render_TruncatesTheTitleButKeepsTheExactPathIntact()",
    "dotnet|tests/CodeReviewDaemon.Sample.Tests/CodeReviewDaemon.Sample.Tests.csproj|CodeReviewDaemon.Sample.Tests.Agents.KnowledgeDigestTests.Render_ValidatesEntriesThatSitBeyondTheCharacterBudgetToo()",
    "dotnet|tests/CodeReviewDaemon.Sample.Tests/CodeReviewDaemon.Sample.Tests.csproj|CodeReviewDaemon.Sample.Tests.Agents.KnowledgeDigestTests.SanitizeBeforeSelect_SurfacesKnowledgeThatAnEscapingTagWouldHaveOutranked()",
    "dotnet|tests/CodeReviewDaemon.Sample.Tests/CodeReviewDaemon.Sample.Tests.csproj|CodeReviewDaemon.Sample.Tests.Agents.KnowledgeDigestTests.SelectRelevant_AProseMentionDoesNotOutrankAnEqualChangedPathMatch()",
    "dotnet|tests/CodeReviewDaemon.Sample.Tests/CodeReviewDaemon.Sample.Tests.csproj|CodeReviewDaemon.Sample.Tests.Agents.KnowledgeDigestTests.SelectRelevant_DoesNotPayTwiceForATokenInBothThePathsAndTheProse()",
    "dotnet|tests/CodeReviewDaemon.Sample.Tests/CodeReviewDaemon.Sample.Tests.csproj|CodeReviewDaemon.Sample.Tests.Agents.KnowledgeDigestTests.SelectRelevant_HonoursMaxEntries()",
    "dotnet|tests/CodeReviewDaemon.Sample.Tests/CodeReviewDaemon.Sample.Tests.csproj|CodeReviewDaemon.Sample.Tests.Agents.KnowledgeDigestTests.SelectRelevant_IgnoresProseBeyondTheScoredPrefix()",
    "dotnet|tests/CodeReviewDaemon.Sample.Tests/CodeReviewDaemon.Sample.Tests.csproj|CodeReviewDaemon.Sample.Tests.Agents.KnowledgeDigestTests.SelectRelevant_PrTitleRetrievesTheLessonWhenNoChangedPathSharesAToken()",
    "dotnet|tests/CodeReviewDaemon.Sample.Tests/CodeReviewDaemon.Sample.Tests.csproj|CodeReviewDaemon.Sample.Tests.Agents.KnowledgeDigestTests.SelectRelevant_ReservesSlotsSoADominantScopeCannotTakeThemAll()",
    "dotnet|tests/CodeReviewDaemon.Sample.Tests/CodeReviewDaemon.Sample.Tests.csproj|CodeReviewDaemon.Sample.Tests.Agents.KnowledgeDigestTests.SelectRelevant_ScoresAPathOnlyWhereThePathIsWhatGetsRendered()",
    "dotnet|tests/CodeReviewDaemon.Sample.Tests/CodeReviewDaemon.Sample.Tests.csproj|CodeReviewDaemon.Sample.Tests.Agents.KnowledgeDigestTests.SelectRelevant_ScoresTheFileOfABlankTitledEntry()",
    "dotnet|tests/CodeReviewDaemon.Sample.Tests/CodeReviewDaemon.Sample.Tests.csproj|CodeReviewDaemon.Sample.Tests.Agents.KnowledgeDigestTests.SelectRelevant_ScoresTheTitleTheReviewerWillActuallyRead()",
    "dotnet|tests/CodeReviewDaemon.Sample.Tests/CodeReviewDaemon.Sample.Tests.csproj|CodeReviewDaemon.Sample.Tests.Agents.KnowledgeDigestTests.SelectRelevant_TagMatchingAChangedPathOutranksNonMatch()",
    "dotnet|tests/CodeReviewDaemon.Sample.Tests/CodeReviewDaemon.Sample.Tests.csproj|CodeReviewDaemon.Sample.Tests.Agents.KnowledgeDigestTests.SelectRelevant_TiesBreakDeterministicallyByUpdatedThenFile()",
    "dotnet|tests/CodeReviewDaemon.Sample.Tests/CodeReviewDaemon.Sample.Tests.csproj|CodeReviewDaemon.Sample.Tests.Agents.KnowledgeDigestTests.SelectRelevant_TreatsEveryBlankScopeAsOneBucketRatherThanOnePerEntry()",
    "dotnet|tests/CodeReviewDaemon.Sample.Tests/CodeReviewDaemon.Sample.Tests.csproj|CodeReviewDaemon.Sample.Tests.Agents.KnowledgeDigestTests.SelectRelevant_WithoutProseRanksExactlyAsPathOnlyScoringDid()",
    "dotnet|tests/CodeReviewDaemon.Sample.Tests/CodeReviewDaemon.Sample.Tests.csproj|CodeReviewDaemon.Sample.Tests.Agents.KnowledgeDigestTests.SelectRelevant_ZeroMatches_StillSurfacesEntriesUpToTheCap()",
    "dotnet|tests/CodeReviewDaemon.Sample.Tests/CodeReviewDaemon.Sample.Tests.csproj|CodeReviewDaemon.Sample.Tests.Configuration.CodeReviewDaemonOptionsTests.Defaults_AreConservativeAndToolAssistedIsOff()",
    "dotnet|tests/CodeReviewDaemon.Sample.Tests/CodeReviewDaemon.Sample.Tests.csproj|CodeReviewDaemon.Sample.Tests.Eval.ModelFamilyTests.A_judge_whose_model_was_never_recorded_carries_the_unresolved_family()",
    "dotnet|tests/CodeReviewDaemon.Sample.Tests/CodeReviewDaemon.Sample.Tests.csproj|CodeReviewDaemon.Sample.Tests.Eval.ModelFamilyTests.The_judge_family_is_derived_from_the_judge_model_not_the_repo_host()",
    "dotnet|tests/CodeReviewDaemon.Sample.Tests/CodeReviewDaemon.Sample.Tests.csproj|CodeReviewDaemon.Sample.Tests.Eval.ModelFamilyTests.The_judge_model_id_is_the_judge_model_and_never_the_repo_host()",
    "dotnet|tests/CodeReviewDaemon.Sample.Tests/CodeReviewDaemon.Sample.Tests.csproj|CodeReviewDaemon.Sample.Tests.Orchestration.CrossRepoCheckoutTests.StoreSubmoduleAllowList_NotToolAssisted_IsEmpty()",
    "dotnet|tests/CodeReviewDaemon.Sample.Tests/CodeReviewDaemon.Sample.Tests.csproj|CodeReviewDaemon.Sample.Tests.Orchestration.DaemonReviewStageExecutorSessionTests.FetchContext_DiffOnly_DoesNotProvisionSession()",
    "dotnet|tests/CodeReviewDaemon.Sample.Tests/CodeReviewDaemon.Sample.Tests.csproj|CodeReviewDaemon.Sample.Tests.Orchestration.DaemonReviewStageExecutorSessionTests.FetchContext_ToolAssisted_ResolvesPerRunSession()",
    "dotnet|tests/CodeReviewDaemon.Sample.Tests/CodeReviewDaemon.Sample.Tests.csproj|CodeReviewDaemon.Sample.Tests.Orchestration.FindingsPersistenceTests.A_freshly_built_payload_round_trips_distinct_shipped_indices_for_duplicate_shipped_titles()",
    "dotnet|tests/CodeReviewDaemon.Sample.Tests/CodeReviewDaemon.Sample.Tests.csproj|CodeReviewDaemon.Sample.Tests.Orchestration.FindingsPersistenceTests.A_freshly_built_payload_round_trips_real_match_scores_including_a_measured_zero()",
    "dotnet|tests/CodeReviewDaemon.Sample.Tests/CodeReviewDaemon.Sample.Tests.csproj|CodeReviewDaemon.Sample.Tests.Orchestration.FindingsPersistenceTests.A_freshly_built_payload_round_trips_shipped_index_for_the_second_duplicate_shipped_title()",
    "dotnet|tests/CodeReviewDaemon.Sample.Tests/CodeReviewDaemon.Sample.Tests.csproj|CodeReviewDaemon.Sample.Tests.Orchestration.FindingsPersistenceTests.Findings_from_a_production_review_are_readable_after_the_store_is_reopened()",
    "dotnet|tests/CodeReviewDaemon.Sample.Tests/CodeReviewDaemon.Sample.Tests.csproj|CodeReviewDaemon.Sample.Tests.Orchestration.FindingsPersistenceTests.The_stored_findings_row_is_its_own_artifact_kind_at_its_own_schema_version()",
    "dotnet|tests/CodeReviewDaemon.Sample.Tests/CodeReviewDaemon.Sample.Tests.csproj|CodeReviewDaemon.Sample.Tests.Orchestration.GatewaySkillSupportGateTests.InProcessPath_NeverConsultsTheGatewayProbe()",
    "dotnet|tests/CodeReviewDaemon.Sample.Tests/CodeReviewDaemon.Sample.Tests.csproj|CodeReviewDaemon.Sample.Tests.Orchestration.GatewaySkillSupportGateTests.S2S_CatalogUnreadable_WarnsAndProceeds_AndRetriesOnTheNextRun()",
    "dotnet|tests/CodeReviewDaemon.Sample.Tests/CodeReviewDaemon.Sample.Tests.csproj|CodeReviewDaemon.Sample.Tests.Orchestration.GatewaySkillSupportGateTests.S2S_GatewayHasTheSkillButNoReviewerSubAgents_AlsoAborts()",
    "dotnet|tests/CodeReviewDaemon.Sample.Tests/CodeReviewDaemon.Sample.Tests.csproj|CodeReviewDaemon.Sample.Tests.Orchestration.GatewaySkillSupportGateTests.S2S_GatewayLacksTheReviewSkill_AbortsTheRunAndStopsTheDaemon()",
    "dotnet|tests/CodeReviewDaemon.Sample.Tests/CodeReviewDaemon.Sample.Tests.csproj|CodeReviewDaemon.Sample.Tests.Orchestration.GatewaySkillSupportGateTests.S2S_GatewaySupported_ReviewProceeds_AndTheCatalogIsProbedOnlyOnce()",
    "dotnet|tests/CodeReviewDaemon.Sample.Tests/CodeReviewDaemon.Sample.Tests.csproj|CodeReviewDaemon.Sample.Tests.Orchestration.GatewaySkillSupportGateTests.S2S_MarketplaceLoadError_IsCarriedIntoTheAbortMessage()",
    "dotnet|tests/CodeReviewDaemon.Sample.Tests/CodeReviewDaemon.Sample.Tests.csproj|CodeReviewDaemon.Sample.Tests.Orchestration.GatewaySkillSupportGateTests.S2S_ProbeCancelled_Propagates_RatherThanBeingTreatedAsAnUnreadableCatalog()",
    "dotnet|tests/CodeReviewDaemon.Sample.Tests/CodeReviewDaemon.Sample.Tests.csproj|CodeReviewDaemon.Sample.Tests.Orchestration.GatewaySkillSupportGateTests.S2S_RequireSkillSupportOff_NeverConsultsTheGateway()",
    "dotnet|tests/CodeReviewDaemon.Sample.Tests/CodeReviewDaemon.Sample.Tests.csproj|CodeReviewDaemon.Sample.Tests.Orchestration.GatewaySkillSupportGateTests.S2S_ToolAssistedReviewOff_StillEnforcesTheGatewayPrerequisite()",
    "dotnet|tests/CodeReviewDaemon.Sample.Tests/CodeReviewDaemon.Sample.Tests.csproj|CodeReviewDaemon.Sample.Tests.Orchestration.HostRetentionTests.Post_Retention_RunsOnHostRunner_NotSandbox()",
    "dotnet|tests/CodeReviewDaemon.Sample.Tests/CodeReviewDaemon.Sample.Tests.csproj|CodeReviewDaemon.Sample.Tests.Orchestration.InfraNarrationFilterTests.Filter_AdjacentFindingAndSandboxBullets_UnderOneSharedPlainHeading_OnlySandboxBulletIsRewritten()",
    "dotnet|tests/CodeReviewDaemon.Sample.Tests/CodeReviewDaemon.Sample.Tests.csproj|CodeReviewDaemon.Sample.Tests.Orchestration.InfraNarrationFilterTests.Filter_BlockerFindingAboutDotnetTestInCi_SurvivesByteForByte()",
    "dotnet|tests/CodeReviewDaemon.Sample.Tests/CodeReviewDaemon.Sample.Tests.csproj|CodeReviewDaemon.Sample.Tests.Orchestration.InfraNarrationFilterTests.Filter_FenceNotAttachedToARewrittenSentence_IsUntouched()",
    "dotnet|tests/CodeReviewDaemon.Sample.Tests/CodeReviewDaemon.Sample.Tests.csproj|CodeReviewDaemon.Sample.Tests.Orchestration.InfraNarrationFilterTests.Filter_FindingsHeading_ExemptsTheWholeSectionIncludingUntaggedNarration()",
    "dotnet|tests/CodeReviewDaemon.Sample.Tests/CodeReviewDaemon.Sample.Tests.csproj|CodeReviewDaemon.Sample.Tests.Orchestration.InfraNarrationFilterTests.Filter_HighFindingAboutMsbuildUnderAFindingsHeading_SurvivesByteForByte()",
    "dotnet|tests/CodeReviewDaemon.Sample.Tests/CodeReviewDaemon.Sample.Tests.csproj|CodeReviewDaemon.Sample.Tests.Orchestration.InfraNarrationFilterTests.Filter_MediumFindingAboutOutboxPostingState_IsNotMovedToTheOperatorLog()",
    "dotnet|tests/CodeReviewDaemon.Sample.Tests/CodeReviewDaemon.Sample.Tests.csproj|CodeReviewDaemon.Sample.Tests.Orchestration.InfraNarrationFilterTests.Filter_MustTaggedFindingWithNoHeadingAtAll_SurvivesByteForByte()",
    "dotnet|tests/CodeReviewDaemon.Sample.Tests/CodeReviewDaemon.Sample.Tests.csproj|CodeReviewDaemon.Sample.Tests.Orchestration.InfraNarrationFilterTests.Filter_OrderedListItem_KeepsTheNumberAndTheRewriteOnOneLine()",
    "dotnet|tests/CodeReviewDaemon.Sample.Tests/CodeReviewDaemon.Sample.Tests.csproj|CodeReviewDaemon.Sample.Tests.Orchestration.InfraNarrationFilterTests.Filter_PostingStateSentenceUnderCriticalHeading_IsNeverMoved()",
    "dotnet|tests/CodeReviewDaemon.Sample.Tests/CodeReviewDaemon.Sample.Tests.csproj|CodeReviewDaemon.Sample.Tests.Orchestration.InfraNarrationFilterTests.Filter_Run160_BareUnavailable_NoNotAtAll_IsRewrittenGenerically()",
    "dotnet|tests/CodeReviewDaemon.Sample.Tests/CodeReviewDaemon.Sample.Tests.csproj|CodeReviewDaemon.Sample.Tests.Orchestration.InfraNarrationFilterTests.Filter_Run17_ShortestPostingStatePositive_IsMoved()",
    "dotnet|tests/CodeReviewDaemon.Sample.Tests/CodeReviewDaemon.Sample.Tests.csproj|CodeReviewDaemon.Sample.Tests.Orchestration.InfraNarrationFilterTests.Filter_Run181_FenceDirectlyAfterRewrittenSentence_IsSweptAway()",
    "dotnet|tests/CodeReviewDaemon.Sample.Tests/CodeReviewDaemon.Sample.Tests.csproj|CodeReviewDaemon.Sample.Tests.Orchestration.InfraNarrationFilterTests.Filter_Run190_SubAgentFailureMatchesNoPattern_KnownGap_Survives()",
    "dotnet|tests/CodeReviewDaemon.Sample.Tests/CodeReviewDaemon.Sample.Tests.csproj|CodeReviewDaemon.Sample.Tests.Orchestration.InfraNarrationFilterTests.Filter_Run221_ProviderTokenPresentButAccessVerbAbsent_ClassifiesAsPostingStateOnly()",
    "dotnet|tests/CodeReviewDaemon.Sample.Tests/CodeReviewDaemon.Sample.Tests.csproj|CodeReviewDaemon.Sample.Tests.Orchestration.InfraNarrationFilterTests.Filter_Run222_CouldNotRun_ChecksOutFailure_IsRewrittenGenerically()",
    "dotnet|tests/CodeReviewDaemon.Sample.Tests/CodeReviewDaemon.Sample.Tests.csproj|CodeReviewDaemon.Sample.Tests.Orchestration.InfraNarrationFilterTests.Filter_Run227_TypeScriptToolingNotACoveredEnvironmentNoun_KnownGap_Survives()",
    "dotnet|tests/CodeReviewDaemon.Sample.Tests/CodeReviewDaemon.Sample.Tests.csproj|CodeReviewDaemon.Sample.Tests.Orchestration.InfraNarrationFilterTests.Filter_Run228_Precedence_SandboxToolingWinsOverProviderVocabularyInSameSentence()",
    "dotnet|tests/CodeReviewDaemon.Sample.Tests/CodeReviewDaemon.Sample.Tests.csproj|CodeReviewDaemon.Sample.Tests.Orchestration.InfraNarrationFilterTests.Filter_Run235_MoveThenKeep_SentenceSplittingInsideOneParagraphUnderPlainHeading()",
    "dotnet|tests/CodeReviewDaemon.Sample.Tests/CodeReviewDaemon.Sample.Tests.csproj|CodeReviewDaemon.Sample.Tests.Orchestration.InfraNarrationFilterTests.Filter_Run240_PostingNounsAndVerbBothWrong_Survives()",
    "dotnet|tests/CodeReviewDaemon.Sample.Tests/CodeReviewDaemon.Sample.Tests.csproj|CodeReviewDaemon.Sample.Tests.Orchestration.InfraNarrationFilterTests.Filter_Run240_TrailingPositiveAtDocumentEnd_IsMoved()",
    "dotnet|tests/CodeReviewDaemon.Sample.Tests/CodeReviewDaemon.Sample.Tests.csproj|CodeReviewDaemon.Sample.Tests.Orchestration.InfraNarrationFilterTests.Filter_Run252_NoWereRunForm_CiBulletsAboveSurviveUntouched()",
    "dotnet|tests/CodeReviewDaemon.Sample.Tests/CodeReviewDaemon.Sample.Tests.csproj|CodeReviewDaemon.Sample.Tests.Orchestration.InfraNarrationFilterTests.Filter_Run256_CiBulletsSurviveWhileDisclaimerIsRewritten()",
    "dotnet|tests/CodeReviewDaemon.Sample.Tests/CodeReviewDaemon.Sample.Tests.csproj|CodeReviewDaemon.Sample.Tests.Orchestration.InfraNarrationFilterTests.Filter_Run264_CiEvidenceSectionWithNoDisclaimerAtAll_IsFullyUntouched()",
    "dotnet|tests/CodeReviewDaemon.Sample.Tests/CodeReviewDaemon.Sample.Tests.csproj|CodeReviewDaemon.Sample.Tests.Orchestration.InfraNarrationFilterTests.Filter_Run264_UnavailableWithNoEnvironmentNoun_Survives()",
    "dotnet|tests/CodeReviewDaemon.Sample.Tests/CodeReviewDaemon.Sample.Tests.csproj|CodeReviewDaemon.Sample.Tests.Orchestration.InfraNarrationFilterTests.Filter_Run277_ExecutionBlockedButNoEnvironmentNoun_Survives()",
    "dotnet|tests/CodeReviewDaemon.Sample.Tests/CodeReviewDaemon.Sample.Tests.csproj|CodeReviewDaemon.Sample.Tests.Orchestration.InfraNarrationFilterTests.Filter_Run283_SentenceSplittingKeepsSecondSentenceOfSameParagraph()",
    "dotnet|tests/CodeReviewDaemon.Sample.Tests/CodeReviewDaemon.Sample.Tests.csproj|CodeReviewDaemon.Sample.Tests.Orchestration.InfraNarrationFilterTests.Filter_Run287_HasNotStartedIsNotACoveredVerbForm_Survives()",
    "dotnet|tests/CodeReviewDaemon.Sample.Tests/CodeReviewDaemon.Sample.Tests.csproj|CodeReviewDaemon.Sample.Tests.Orchestration.InfraNarrationFilterTests.Filter_Run287_PolarityMismatch_AvailableNotNotAvailable_Survives()",
    "dotnet|tests/CodeReviewDaemon.Sample.Tests/CodeReviewDaemon.Sample.Tests.csproj|CodeReviewDaemon.Sample.Tests.Orchestration.InfraNarrationFilterTests.Filter_Run287_RetryPolicyFindingSharesNoVocabulary_Survives()",
    "dotnet|tests/CodeReviewDaemon.Sample.Tests/CodeReviewDaemon.Sample.Tests.csproj|CodeReviewDaemon.Sample.Tests.Orchestration.InfraNarrationFilterTests.Filter_Run41_CouldNotBeRun_IsRewrittenGenerically()",
    "dotnet|tests/CodeReviewDaemon.Sample.Tests/CodeReviewDaemon.Sample.Tests.csproj|CodeReviewDaemon.Sample.Tests.Orchestration.InfraNarrationFilterTests.Filter_Run44_PostingVerbIsWrongForm_Survives()",
    "dotnet|tests/CodeReviewDaemon.Sample.Tests/CodeReviewDaemon.Sample.Tests.csproj|CodeReviewDaemon.Sample.Tests.Orchestration.InfraNarrationFilterTests.Filter_Run54_ProviderHttpOnly_OneLongSemicolonSentence_IsMoved()",
    "dotnet|tests/CodeReviewDaemon.Sample.Tests/CodeReviewDaemon.Sample.Tests.csproj|CodeReviewDaemon.Sample.Tests.Orchestration.InfraNarrationFilterTests.Filter_Run64_ProviderHttpAndPostingStateCombinedInOneSentence_IsMovedOnce()",
    "dotnet|tests/CodeReviewDaemon.Sample.Tests/CodeReviewDaemon.Sample.Tests.csproj|CodeReviewDaemon.Sample.Tests.Orchestration.InfraNarrationFilterTests.Filter_Run77_TwoDistinctSubtagsFromOneParagraph_ProduceTwoMovedNotes()",
    "dotnet|tests/CodeReviewDaemon.Sample.Tests/CodeReviewDaemon.Sample.Tests.csproj|CodeReviewDaemon.Sample.Tests.Orchestration.InfraNarrationFilterTests.Filter_Run78_NonStandardPostingNouns_KnownGap_Survives()",
    "dotnet|tests/CodeReviewDaemon.Sample.Tests/CodeReviewDaemon.Sample.Tests.csproj|CodeReviewDaemon.Sample.Tests.Orchestration.InfraNarrationFilterTests.Filter_Run93_ModifiedVerbVariant_IsMovedWithPostingStateSubTag()",
    "dotnet|tests/CodeReviewDaemon.Sample.Tests/CodeReviewDaemon.Sample.Tests.csproj|CodeReviewDaemon.Sample.Tests.Orchestration.InfraNarrationFilterTests.Filter_Run9_PostingStatePrimaryForm_IsMovedWithPostingStateSubTag()",
    "dotnet|tests/CodeReviewDaemon.Sample.Tests/CodeReviewDaemon.Sample.Tests.csproj|CodeReviewDaemon.Sample.Tests.Orchestration.InfraNarrationFilterTests.Filter_SandboxSentenceUnderBlockerHeading_IsNeverRewritten()",
    "dotnet|tests/CodeReviewDaemon.Sample.Tests/CodeReviewDaemon.Sample.Tests.csproj|CodeReviewDaemon.Sample.Tests.Orchestration.InfraNarrationFilterTests.Filter_TableRow_StaysOnOneLineWithItsSurvivingCellText()",
    "dotnet|tests/CodeReviewDaemon.Sample.Tests/CodeReviewDaemon.Sample.Tests.csproj|CodeReviewDaemon.Sample.Tests.Orchestration.InfraNarrationFilterTests.Filter_TaggedFindingUnderAProcessHeading_SurvivesOnItsOwnTagAlone()",
    "dotnet|tests/CodeReviewDaemon.Sample.Tests/CodeReviewDaemon.Sample.Tests.csproj|CodeReviewDaemon.Sample.Tests.Orchestration.InfraNarrationFilterTests.Filter_TwoSentenceBullet_KeepsBothSentencesOnTheBulletLine()",
    "dotnet|tests/CodeReviewDaemon.Sample.Tests/CodeReviewDaemon.Sample.Tests.csproj|CodeReviewDaemon.Sample.Tests.Orchestration.InfraNarrationFilterTests.HasAuthorFacingContent_ignores_scaffolding_and_reports_only_readable_content(string,bool)",
    "dotnet|tests/CodeReviewDaemon.Sample.Tests/CodeReviewDaemon.Sample.Tests.csproj|CodeReviewDaemon.Sample.Tests.Orchestration.PrLifecycleSweeperTests.Sweep_defers_the_merge_when_knowledge_extraction_throws()",
    "dotnet|tests/CodeReviewDaemon.Sample.Tests/CodeReviewDaemon.Sample.Tests.csproj|CodeReviewDaemon.Sample.Tests.Orchestration.PrLifecycleSweeperTests.Sweep_deletes_the_notes_branch_of_an_abandoned_PR_and_never_merges()",
    "dotnet|tests/CodeReviewDaemon.Sample.Tests/CodeReviewDaemon.Sample.Tests.csproj|CodeReviewDaemon.Sample.Tests.Orchestration.PrLifecycleSweeperTests.Sweep_does_not_re_resolve_a_merged_PR_on_a_later_sweep()",
    "dotnet|tests/CodeReviewDaemon.Sample.Tests/CodeReviewDaemon.Sample.Tests.csproj|CodeReviewDaemon.Sample.Tests.Orchestration.PrLifecycleSweeperTests.Sweep_does_not_run_knowledge_extraction_for_abandoned_or_open_PRs()",
    "dotnet|tests/CodeReviewDaemon.Sample.Tests/CodeReviewDaemon.Sample.Tests.csproj|CodeReviewDaemon.Sample.Tests.Orchestration.PrLifecycleSweeperTests.Sweep_isolates_a_per_PR_lifecycle_lookup_failure_so_the_remaining_PRs_still_resolve()",
    "dotnet|tests/CodeReviewDaemon.Sample.Tests/CodeReviewDaemon.Sample.Tests.csproj|CodeReviewDaemon.Sample.Tests.Orchestration.PrLifecycleSweeperTests.Sweep_leaves_the_notes_branch_intact_when_knowledge_extraction_fails_so_the_next_sweep_retries()",
    "dotnet|tests/CodeReviewDaemon.Sample.Tests/CodeReviewDaemon.Sample.Tests.csproj|CodeReviewDaemon.Sample.Tests.Orchestration.PrLifecycleSweeperTests.Sweep_leaves_the_notes_branch_of_a_merged_PR_when_merge_on_close_is_disabled()",
    "dotnet|tests/CodeReviewDaemon.Sample.Tests/CodeReviewDaemon.Sample.Tests.csproj|CodeReviewDaemon.Sample.Tests.Orchestration.PrLifecycleSweeperTests.Sweep_merges_anyway_once_knowledge_extraction_has_exhausted_its_retries()",
    "dotnet|tests/CodeReviewDaemon.Sample.Tests/CodeReviewDaemon.Sample.Tests.csproj|CodeReviewDaemon.Sample.Tests.Orchestration.PrLifecycleSweeperTests.Sweep_merges_immediately_when_knowledge_extraction_declines()",
    "dotnet|tests/CodeReviewDaemon.Sample.Tests/CodeReviewDaemon.Sample.Tests.csproj|CodeReviewDaemon.Sample.Tests.Orchestration.PrLifecycleSweeperTests.Sweep_merges_the_notes_branch_of_a_merged_PR_when_merge_on_close_is_enabled()",
    "dotnet|tests/CodeReviewDaemon.Sample.Tests/CodeReviewDaemon.Sample.Tests.csproj|CodeReviewDaemon.Sample.Tests.Orchestration.PrLifecycleSweeperTests.Sweep_retries_a_merged_PR_whose_merge_push_failed()",
    "dotnet|tests/CodeReviewDaemon.Sample.Tests/CodeReviewDaemon.Sample.Tests.csproj|CodeReviewDaemon.Sample.Tests.Orchestration.PrLifecycleSweeperTests.Sweep_runs_knowledge_extraction_before_merging_a_merged_PR()",
    "dotnet|tests/CodeReviewDaemon.Sample.Tests/CodeReviewDaemon.Sample.Tests.csproj|CodeReviewDaemon.Sample.Tests.Orchestration.PrLifecycleSweeperTests.Sweep_takes_no_action_for_an_open_PR()",
    "dotnet|tests/CodeReviewDaemon.Sample.Tests/CodeReviewDaemon.Sample.Tests.csproj|CodeReviewDaemon.Sample.Tests.Orchestration.PrOrchestratorRetryTests.A_backing_off_run_is_skipped_until_the_backoff_elapses()",
    "dotnet|tests/CodeReviewDaemon.Sample.Tests/CodeReviewDaemon.Sample.Tests.csproj|CodeReviewDaemon.Sample.Tests.Orchestration.PrOrchestratorRetryTests.A_barrier_deadline_at_Reviewed_is_charged_to_the_retry_budget()",
    "dotnet|tests/CodeReviewDaemon.Sample.Tests/CodeReviewDaemon.Sample.Tests.csproj|CodeReviewDaemon.Sample.Tests.Orchestration.PrOrchestratorRetryTests.A_delivered_park_notice_is_never_sent_a_second_time()",
    "dotnet|tests/CodeReviewDaemon.Sample.Tests/CodeReviewDaemon.Sample.Tests.csproj|CodeReviewDaemon.Sample.Tests.Orchestration.PrOrchestratorRetryTests.A_failure_after_ContextReady_is_not_parked_by_the_context_retry_budget()",
    "dotnet|tests/CodeReviewDaemon.Sample.Tests/CodeReviewDaemon.Sample.Tests.csproj|CodeReviewDaemon.Sample.Tests.Orchestration.PrOrchestratorRetryTests.A_governed_stage_success_clears_the_durable_failure_count()",
    "dotnet|tests/CodeReviewDaemon.Sample.Tests/CodeReviewDaemon.Sample.Tests.csproj|CodeReviewDaemon.Sample.Tests.Orchestration.PrOrchestratorRetryTests.A_park_notice_that_failed_to_deliver_is_retried_on_a_later_poll()",
    "dotnet|tests/CodeReviewDaemon.Sample.Tests/CodeReviewDaemon.Sample.Tests.csproj|CodeReviewDaemon.Sample.Tests.Orchestration.PrOrchestratorRetryTests.A_park_reason_carries_a_fixed_phrase_and_never_the_exception_text()",
    "dotnet|tests/CodeReviewDaemon.Sample.Tests/CodeReviewDaemon.Sample.Tests.csproj|CodeReviewDaemon.Sample.Tests.Orchestration.PrOrchestratorRetryTests.A_parked_run_handed_to_the_reconcile_entry_is_attempted_again()",
    "dotnet|tests/CodeReviewDaemon.Sample.Tests/CodeReviewDaemon.Sample.Tests.csproj|CodeReviewDaemon.Sample.Tests.Orchestration.PrOrchestratorRetryTests.A_parked_run_is_skipped_on_the_next_poll_without_calling_the_executor()",
    "dotnet|tests/CodeReviewDaemon.Sample.Tests/CodeReviewDaemon.Sample.Tests.csproj|CodeReviewDaemon.Sample.Tests.Orchestration.PrOrchestratorRetryTests.A_reconcile_entry_cannot_revive_a_permanently_parked_run()",
    "dotnet|tests/CodeReviewDaemon.Sample.Tests/CodeReviewDaemon.Sample.Tests.csproj|CodeReviewDaemon.Sample.Tests.Orchestration.PrOrchestratorRetryTests.A_replayed_park_notice_refuses_a_park_reason_the_current_vocabulary_could_not_have_written()",
    "dotnet|tests/CodeReviewDaemon.Sample.Tests/CodeReviewDaemon.Sample.Tests.csproj|CodeReviewDaemon.Sample.Tests.Orchestration.PrOrchestratorRetryTests.A_replayed_park_notice_refuses_a_recognised_phrase_under_a_stage_that_does_not_exist()",
    "dotnet|tests/CodeReviewDaemon.Sample.Tests/CodeReviewDaemon.Sample.Tests.csproj|CodeReviewDaemon.Sample.Tests.Orchestration.PrOrchestratorRetryTests.A_replayed_park_notice_still_carries_the_specific_phrase_a_real_park_wrote()",
    "dotnet|tests/CodeReviewDaemon.Sample.Tests/CodeReviewDaemon.Sample.Tests.csproj|CodeReviewDaemon.Sample.Tests.Orchestration.PrOrchestratorRetryTests.A_review_host_contract_failure_at_Reviewed_is_charged_to_the_retry_budget()",
    "dotnet|tests/CodeReviewDaemon.Sample.Tests/CodeReviewDaemon.Sample.Tests.csproj|CodeReviewDaemon.Sample.Tests.Orchestration.PrOrchestratorRetryTests.A_run_parks_permanently_after_the_durable_attempt_budget_is_spent()",
    "dotnet|tests/CodeReviewDaemon.Sample.Tests/CodeReviewDaemon.Sample.Tests.csproj|CodeReviewDaemon.Sample.Tests.Orchestration.PrOrchestratorRetryTests.A_slot_prep_failure_is_charged_to_the_retry_budget_at_every_stage_that_re_prepares(string)",
    "dotnet|tests/CodeReviewDaemon.Sample.Tests/CodeReviewDaemon.Sample.Tests.csproj|CodeReviewDaemon.Sample.Tests.Orchestration.PrOrchestratorRetryTests.A_transient_failure_at_Posted_still_retries_after_the_slot_prep_widening()",
    "dotnet|tests/CodeReviewDaemon.Sample.Tests/CodeReviewDaemon.Sample.Tests.csproj|CodeReviewDaemon.Sample.Tests.Orchestration.PrOrchestratorRetryTests.An_azure_devops_park_notice_reaches_the_publisher_that_serves_it()",
    "dotnet|tests/CodeReviewDaemon.Sample.Tests/CodeReviewDaemon.Sample.Tests.csproj|CodeReviewDaemon.Sample.Tests.Orchestration.PrOrchestratorRetryTests.An_ordinary_failure_at_Reviewed_is_not_charged_to_the_retry_budget()",
    "dotnet|tests/CodeReviewDaemon.Sample.Tests/CodeReviewDaemon.Sample.Tests.csproj|CodeReviewDaemon.Sample.Tests.Orchestration.PrOrchestratorRetryTests.An_unreadable_review_checkpoint_is_charged_to_the_retry_budget()",
    "dotnet|tests/CodeReviewDaemon.Sample.Tests/CodeReviewDaemon.Sample.Tests.csproj|CodeReviewDaemon.Sample.Tests.Orchestration.PrOrchestratorRetryTests.Every_slot_recovery_failure_at_a_later_stage_is_charged_to_the_retry_budget(string)",
    "dotnet|tests/CodeReviewDaemon.Sample.Tests/CodeReviewDaemon.Sample.Tests.csproj|CodeReviewDaemon.Sample.Tests.Orchestration.PrOrchestratorRetryTests.Only_a_governed_failure_charges_the_durable_budget()",
    "dotnet|tests/CodeReviewDaemon.Sample.Tests/CodeReviewDaemon.Sample.Tests.csproj|CodeReviewDaemon.Sample.Tests.Orchestration.PrOrchestratorRetryTests.Parking_is_once_only_and_notifies_once()",
    "dotnet|tests/CodeReviewDaemon.Sample.Tests/CodeReviewDaemon.Sample.Tests.csproj|CodeReviewDaemon.Sample.Tests.Orchestration.PrOrchestratorRetryTests.The_governor_reset_does_not_clear_the_durable_failure_count()",
    "dotnet|tests/CodeReviewDaemon.Sample.Tests/CodeReviewDaemon.Sample.Tests.csproj|CodeReviewDaemon.Sample.Tests.Orchestration.PrOrchestratorRetryTests.The_permanent_park_debug_log_refuses_a_park_reason_the_current_vocabulary_could_not_have_written()",
    "dotnet|tests/CodeReviewDaemon.Sample.Tests/CodeReviewDaemon.Sample.Tests.csproj|CodeReviewDaemon.Sample.Tests.Orchestration.PrOrchestratorRetryTests.The_permanent_park_debug_log_still_carries_the_specific_phrase_a_real_park_wrote()",
    "dotnet|tests/CodeReviewDaemon.Sample.Tests/CodeReviewDaemon.Sample.Tests.csproj|CodeReviewDaemon.Sample.Tests.Orchestration.PrOrchestratorRetryTests.The_reconcile_entry_does_not_leave_the_park_lifted_for_the_poll()",
    "dotnet|tests/CodeReviewDaemon.Sample.Tests/CodeReviewDaemon.Sample.Tests.csproj|CodeReviewDaemon.Sample.Tests.Orchestration.ReviewFindingReconcilerTests.A_dropped_finding_carries_a_zero_score_and_zero_tied_candidates()",
    "dotnet|tests/CodeReviewDaemon.Sample.Tests/CodeReviewDaemon.Sample.Tests.csproj|CodeReviewDaemon.Sample.Tests.Orchestration.ReviewFindingReconcilerTests.An_unambiguous_join_records_its_score_and_a_tied_count_of_one()",
    "dotnet|tests/CodeReviewDaemon.Sample.Tests/CodeReviewDaemon.Sample.Tests.csproj|CodeReviewDaemon.Sample.Tests.Orchestration.ReviewFindingReconcilerTests.Duplicate_shipped_titles_are_counted_as_distinct_identities_not_collapsed()",
    "dotnet|tests/CodeReviewDaemon.Sample.Tests/CodeReviewDaemon.Sample.Tests.csproj|CodeReviewDaemon.Sample.Tests.Orchestration.ReviewFindingReconcilerTests.Parser_health_reports_uncited_orphaned_and_ambiguous_counts_separately_from_the_outcomes()",
    "dotnet|tests/CodeReviewDaemon.Sample.Tests/CodeReviewDaemon.Sample.Tests.csproj|CodeReviewDaemon.Sample.Tests.Orchestration.ReviewFindingReconcilerTests.The_rendered_Match_column_flags_a_tie_with_its_candidate_count()",
    "dotnet|tests/CodeReviewDaemon.Sample.Tests/CodeReviewDaemon.Sample.Tests.csproj|CodeReviewDaemon.Sample.Tests.Orchestration.ReviewFindingReconcilerTests.The_rendered_Match_column_shows_a_dash_for_a_dropped_row_and_the_score_for_a_kept_one()",
    "dotnet|tests/CodeReviewDaemon.Sample.Tests/CodeReviewDaemon.Sample.Tests.csproj|CodeReviewDaemon.Sample.Tests.Orchestration.ReviewFindingReconcilerTests.Two_shipped_items_scoring_equally_are_recorded_as_a_tie_and_the_first_seen_one_wins()",
    "dotnet|tests/CodeReviewDaemon.Sample.Tests/CodeReviewDaemon.Sample.Tests.csproj|CodeReviewDaemon.Sample.Tests.Orchestration.ReviewNotesArtifactBuilderTests.A_count_of_findings_is_not_itself_a_finding()",
    "dotnet|tests/CodeReviewDaemon.Sample.Tests/CodeReviewDaemon.Sample.Tests.csproj|CodeReviewDaemon.Sample.Tests.Orchestration.ReviewNotesArtifactBuilderTests.A_dependency_downgrade_in_the_reviewed_code_is_not_a_disposition()",
    "dotnet|tests/CodeReviewDaemon.Sample.Tests/CodeReviewDaemon.Sample.Tests.csproj|CodeReviewDaemon.Sample.Tests.Orchestration.ReviewNotesArtifactBuilderTests.A_disposition_the_daemon_cannot_attribute_is_listed_not_attached()",
    "dotnet|tests/CodeReviewDaemon.Sample.Tests/CodeReviewDaemon.Sample.Tests.csproj|CodeReviewDaemon.Sample.Tests.Orchestration.ReviewNotesArtifactBuilderTests.A_disposition_the_review_stated_about_a_finding_is_recognised()",
    "dotnet|tests/CodeReviewDaemon.Sample.Tests/CodeReviewDaemon.Sample.Tests.csproj|CodeReviewDaemon.Sample.Tests.Orchestration.ReviewNotesArtifactBuilderTests.A_finding_is_recorded_with_its_severity_as_tokens_not_only_as_prose()",
    "dotnet|tests/CodeReviewDaemon.Sample.Tests/CodeReviewDaemon.Sample.Tests.csproj|CodeReviewDaemon.Sample.Tests.Orchestration.ReviewNotesArtifactBuilderTests.A_finding_the_review_shipped_as_a_question_is_recorded_as_reframed()",
    "dotnet|tests/CodeReviewDaemon.Sample.Tests/CodeReviewDaemon.Sample.Tests.csproj|CodeReviewDaemon.Sample.Tests.Orchestration.ReviewNotesArtifactBuilderTests.A_finding_the_review_shipped_at_a_different_severity_records_BOTH_severities()",
    "dotnet|tests/CodeReviewDaemon.Sample.Tests/CodeReviewDaemon.Sample.Tests.csproj|CodeReviewDaemon.Sample.Tests.Orchestration.ReviewNotesArtifactBuilderTests.A_finding_the_shipped_review_never_cites_is_still_on_the_record_as_dropped()",
    "dotnet|tests/CodeReviewDaemon.Sample.Tests/CodeReviewDaemon.Sample.Tests.csproj|CodeReviewDaemon.Sample.Tests.Orchestration.ReviewNotesArtifactBuilderTests.A_path_that_merely_ends_with_another_is_not_the_same_file()",
    "dotnet|tests/CodeReviewDaemon.Sample.Tests/CodeReviewDaemon.Sample.Tests.csproj|CodeReviewDaemon.Sample.Tests.Orchestration.ReviewNotesArtifactBuilderTests.A_reason_the_shipped_review_actually_stated_is_quoted_verbatim()",
    "dotnet|tests/CodeReviewDaemon.Sample.Tests/CodeReviewDaemon.Sample.Tests.csproj|CodeReviewDaemon.Sample.Tests.Orchestration.ReviewNotesArtifactBuilderTests.A_review_that_stated_no_disposition_says_so_rather_than_omitting_the_section()",
    "dotnet|tests/CodeReviewDaemon.Sample.Tests/CodeReviewDaemon.Sample.Tests.csproj|CodeReviewDaemon.Sample.Tests.Orchestration.ReviewNotesArtifactBuilderTests.A_round_whose_reviewers_found_nothing_records_a_zero_rather_than_no_row()",
    "dotnet|tests/CodeReviewDaemon.Sample.Tests/CodeReviewDaemon.Sample.Tests.csproj|CodeReviewDaemon.Sample.Tests.Orchestration.ReviewNotesArtifactBuilderTests.A_round_with_no_shipped_review_records_the_absence_rather_than_a_page_of_losses()",
    "dotnet|tests/CodeReviewDaemon.Sample.Tests/CodeReviewDaemon.Sample.Tests.csproj|CodeReviewDaemon.Sample.Tests.Orchestration.ReviewNotesArtifactBuilderTests.A_severity_change_is_recorded_with_both_sides_of_the_move()",
    "dotnet|tests/CodeReviewDaemon.Sample.Tests/CodeReviewDaemon.Sample.Tests.csproj|CodeReviewDaemon.Sample.Tests.Orchestration.ReviewNotesArtifactBuilderTests.A_severity_move_needs_no_finding_noun_to_count_as_a_disposition()",
    "dotnet|tests/CodeReviewDaemon.Sample.Tests/CodeReviewDaemon.Sample.Tests.csproj|CodeReviewDaemon.Sample.Tests.Orchestration.ReviewNotesArtifactBuilderTests.An_item_that_was_already_a_question_and_stayed_one_was_not_reframed()",
    "dotnet|tests/CodeReviewDaemon.Sample.Tests/CodeReviewDaemon.Sample.Tests.csproj|CodeReviewDaemon.Sample.Tests.Orchestration.ReviewNotesArtifactBuilderTests.An_unexplained_demotion_is_recorded_as_unexplained_rather_than_given_a_reason()",
    "dotnet|tests/CodeReviewDaemon.Sample.Tests/CodeReviewDaemon.Sample.Tests.csproj|CodeReviewDaemon.Sample.Tests.Orchestration.ReviewNotesArtifactBuilderTests.Every_finding_the_extractor_saw_reaches_the_record()",
    "dotnet|tests/CodeReviewDaemon.Sample.Tests/CodeReviewDaemon.Sample.Tests.csproj|CodeReviewDaemon.Sample.Tests.Orchestration.ReviewNotesArtifactBuilderTests.Findings_bucket_by_severity_without_reparsing_the_prose()",
    "dotnet|tests/CodeReviewDaemon.Sample.Tests/CodeReviewDaemon.Sample.Tests.csproj|CodeReviewDaemon.Sample.Tests.Orchestration.ReviewNotesArtifactBuilderTests.Ordinary_review_structure_does_not_inflate_the_finding_count()",
    "dotnet|tests/CodeReviewDaemon.Sample.Tests/CodeReviewDaemon.Sample.Tests.csproj|CodeReviewDaemon.Sample.Tests.Orchestration.ReviewNotesArtifactBuilderTests.Prose_about_the_codes_behaviour_is_not_quoted_as_an_editorial_reason()",
    "dotnet|tests/CodeReviewDaemon.Sample.Tests/CodeReviewDaemon.Sample.Tests.csproj|CodeReviewDaemon.Sample.Tests.Orchestration.ReviewNotesArtifactBuilderTests.The_disposition_tally_is_logged_on_a_build_that_reconciled_nothing()",
    "dotnet|tests/CodeReviewDaemon.Sample.Tests/CodeReviewDaemon.Sample.Tests.csproj|CodeReviewDaemon.Sample.Tests.Orchestration.ReviewNotesArtifactBuilderTests.The_reconciliation_table_is_bounded_but_its_totals_still_count_every_finding()",
    "dotnet|tests/CodeReviewDaemon.Sample.Tests/CodeReviewDaemon.Sample.Tests.csproj|CodeReviewDaemon.Sample.Tests.Orchestration.ReviewNotesArtifactBuilderTests.The_record_and_the_rendered_table_come_off_one_reconcile_of_one_list()",
    "dotnet|tests/CodeReviewDaemon.Sample.Tests/CodeReviewDaemon.Sample.Tests.csproj|CodeReviewDaemon.Sample.Tests.Orchestration.ReviewNotesArtifactBuilderTests.The_record_carries_the_provenance_a_later_query_needs_to_be_windowed()",
    "dotnet|tests/CodeReviewDaemon.Sample.Tests/CodeReviewDaemon.Sample.Tests.csproj|CodeReviewDaemon.Sample.Tests.Orchestration.ReviewNotesArtifactBuilderTests.The_record_spells_an_outcome_the_same_way_the_reconciliation_table_does()",
    "dotnet|tests/CodeReviewDaemon.Sample.Tests/CodeReviewDaemon.Sample.Tests.csproj|CodeReviewDaemon.Sample.Tests.Orchestration.ReviewNotesArtifactBuilderTests.The_same_file_at_a_line_the_review_never_mentions_is_not_a_match()",
    "dotnet|tests/CodeReviewDaemon.Sample.Tests/CodeReviewDaemon.Sample.Tests.csproj|CodeReviewDaemon.Sample.Tests.Orchestration.ReviewNotesArtifactBuilderTests.The_word_question_in_a_sentence_does_not_make_a_question_item()",
    "dotnet|tests/CodeReviewDaemon.Sample.Tests/CodeReviewDaemon.Sample.Tests.csproj|CodeReviewDaemon.Sample.Tests.Orchestration.ReviewNotesArtifactBuilderTests.Two_reviewers_sharing_a_label_are_each_credited_only_with_their_own_rows()",
    "dotnet|tests/CodeReviewDaemon.Sample.Tests/CodeReviewDaemon.Sample.Tests.csproj|CodeReviewDaemon.Sample.Tests.Orchestration.ReviewNotesArtifactBuilderTests.Two_specialists_landing_on_one_shipped_finding_are_recorded_as_merged()",
    "dotnet|tests/CodeReviewDaemon.Sample.Tests/CodeReviewDaemon.Sample.Tests.csproj|CodeReviewDaemon.Sample.Tests.Orchestration.ReviewNotesArtifactBuilderTests.Without_the_shipped_review_body_nothing_is_reported_as_lost()",
    "dotnet|tests/CodeReviewDaemon.Sample.Tests/CodeReviewDaemon.Sample.Tests.csproj|CodeReviewDaemon.Sample.Tests.Orchestration.ReviewSessionProvisionerTests.DestroyAsync_TearsDownTheRunSession()",
    "dotnet|tests/CodeReviewDaemon.Sample.Tests/CodeReviewDaemon.Sample.Tests.csproj|CodeReviewDaemon.Sample.Tests.Orchestration.ReviewSessionProvisionerTests.DestroyAsync_does_not_strip_read_only_through_a_link_planted_in_the_host_workspace()",
    "dotnet|tests/CodeReviewDaemon.Sample.Tests/CodeReviewDaemon.Sample.Tests.csproj|CodeReviewDaemon.Sample.Tests.Orchestration.ReviewSessionProvisionerTests.DestroyAsync_logs_a_containment_refusal_as_an_error_and_leaves_the_workspace_standing()",
    "dotnet|tests/CodeReviewDaemon.Sample.Tests/CodeReviewDaemon.Sample.Tests.csproj|CodeReviewDaemon.Sample.Tests.Orchestration.ReviewSessionProvisionerTests.DestroyAsync_logs_a_refused_unlink_as_an_error_rather_than_a_best_effort_warning()",
    "dotnet|tests/CodeReviewDaemon.Sample.Tests/CodeReviewDaemon.Sample.Tests.csproj|CodeReviewDaemon.Sample.Tests.Orchestration.ReviewSessionProvisionerTests.DestroyAsync_still_clears_read_only_and_deletes_a_legitimate_host_workspace()",
    "dotnet|tests/CodeReviewDaemon.Sample.Tests/CodeReviewDaemon.Sample.Tests.csproj|CodeReviewDaemon.Sample.Tests.Orchestration.ReviewSessionProvisionerTests.DestroyAsync_unlinks_a_file_symlink_inside_the_workspace_and_still_completes()",
    "dotnet|tests/CodeReviewDaemon.Sample.Tests/CodeReviewDaemon.Sample.Tests.csproj|CodeReviewDaemon.Sample.Tests.Orchestration.ReviewSessionProvisionerTests.GetOrCreateAsync_ReturnsNull_WhenDiskSpaceProbeReportsInsufficientSpace()",
    "dotnet|tests/CodeReviewDaemon.Sample.Tests/CodeReviewDaemon.Sample.Tests.csproj|CodeReviewDaemon.Sample.Tests.Orchestration.ReviewSessionProvisionerTests.GetOrCreateAsync_SameRun_ReusesOneSession()",
    "dotnet|tests/CodeReviewDaemon.Sample.Tests/CodeReviewDaemon.Sample.Tests.csproj|CodeReviewDaemon.Sample.Tests.Orchestration.ReviewSessionProvisionerTests.GetOrCreateForSlotAsync_FallsBackToPerRunMount_WhenNoWorkspaceBaseConfigured()",
    "dotnet|tests/CodeReviewDaemon.Sample.Tests/CodeReviewDaemon.Sample.Tests.csproj|CodeReviewDaemon.Sample.Tests.Orchestration.ReviewSessionProvisionerTests.GetOrCreateForSlotAsync_FallsBackToPerRunMount_WhenSlotEscapesTheWorkspaceBase()",
    "dotnet|tests/CodeReviewDaemon.Sample.Tests/CodeReviewDaemon.Sample.Tests.csproj|CodeReviewDaemon.Sample.Tests.Orchestration.ReviewSessionProvisionerTests.GetOrCreateForSlotAsync_MountsTheSlotRelativeToTheWorkspaceBase()",
    "dotnet|tests/CodeReviewDaemon.Sample.Tests/CodeReviewDaemon.Sample.Tests.csproj|CodeReviewDaemon.Sample.Tests.Orchestration.ReviewSessionProvisionerTests.GetOrCreateRequiredForSlotAsync_MountsTheExactSlot()",
    "dotnet|tests/CodeReviewDaemon.Sample.Tests/CodeReviewDaemon.Sample.Tests.csproj|CodeReviewDaemon.Sample.Tests.Orchestration.ReviewSessionProvisionerTests.GetOrCreateRequiredForSlotAsync_RejectsAnUnrepresentableSlot(string?,string)",
    "dotnet|tests/CodeReviewDaemon.Sample.Tests/CodeReviewDaemon.Sample.Tests.csproj|CodeReviewDaemon.Sample.Tests.Orchestration.RunCleanupTests.Posted_DiffOnly_NeverConsultsTheProvisionerForCleanup()",
    "dotnet|tests/CodeReviewDaemon.Sample.Tests/CodeReviewDaemon.Sample.Tests.csproj|CodeReviewDaemon.Sample.Tests.Orchestration.RunCleanupTests.Posted_TerminalCleanup_DestroysSessionAndRemovesHostDir()",
    "dotnet|tests/CodeReviewDaemon.Sample.Tests/CodeReviewDaemon.Sample.Tests.csproj|CodeReviewDaemon.Sample.Tests.Orchestration.RunProvenanceTests.A_null_hash_leaves_a_previously_recorded_one_standing()",
    "dotnet|tests/CodeReviewDaemon.Sample.Tests/CodeReviewDaemon.Sample.Tests.csproj|CodeReviewDaemon.Sample.Tests.Orchestration.RunProvenanceTests.A_run_resumed_under_a_different_prompt_records_the_new_hash_not_the_stale_one()",
    "dotnet|tests/CodeReviewDaemon.Sample.Tests/CodeReviewDaemon.Sample.Tests.csproj|CodeReviewDaemon.Sample.Tests.Orchestration.RunProvenanceTests.Dispatching_a_review_records_the_prompt_template_hash_on_the_persisted_run()",
    "dotnet|tests/CodeReviewDaemon.Sample.Tests/CodeReviewDaemon.Sample.Tests.csproj|CodeReviewDaemon.Sample.Tests.Orchestration.RunProvenanceTests.The_hash_covers_the_live_templates_and_moves_when_either_of_them_changes()",
    "dotnet|tests/CodeReviewDaemon.Sample.Tests/CodeReviewDaemon.Sample.Tests.csproj|CodeReviewDaemon.Sample.Tests.Orchestration.RunProvenanceTests.The_prompt_template_hash_is_a_stable_short_digest_of_this_build()",
    "dotnet|tests/CodeReviewDaemon.Sample.Tests/CodeReviewDaemon.Sample.Tests.csproj|CodeReviewDaemon.Sample.Tests.Orchestration.RunProvenanceTests.Two_template_pairs_that_concatenate_alike_are_still_different_digests()",
    "dotnet|tests/CodeReviewDaemon.Sample.Tests/CodeReviewDaemon.Sample.Tests.csproj|CodeReviewDaemon.Sample.Tests.Orchestration.SandboxBuildToolingTests.AFailedProbeThatStillPrinted_IsAbsence_NotAVersionMadeOfItsErrorText()",
    "dotnet|tests/CodeReviewDaemon.Sample.Tests/CodeReviewDaemon.Sample.Tests.csproj|CodeReviewDaemon.Sample.Tests.Orchestration.SandboxBuildToolingTests.AFirstRunBanner_DoesNotLandInThePrompt_OnlyTheVersionBehindIt()",
    "dotnet|tests/CodeReviewDaemon.Sample.Tests/CodeReviewDaemon.Sample.Tests.csproj|CodeReviewDaemon.Sample.Tests.Orchestration.SandboxBuildToolingTests.AProbeThatSucceedsButPrintsNothing_IsNotReportedAsAnSdkWithoutAVersion()",
    "dotnet|tests/CodeReviewDaemon.Sample.Tests/CodeReviewDaemon.Sample.Tests.csproj|CodeReviewDaemon.Sample.Tests.Orchestration.SandboxBuildToolingTests.AnIndeterminateProbe_IsRetriedOnTheNextReview_NotCachedForTheProcessLifetime()",
    "dotnet|tests/CodeReviewDaemon.Sample.Tests/CodeReviewDaemon.Sample.Tests.csproj|CodeReviewDaemon.Sample.Tests.Orchestration.SandboxBuildToolingTests.AnSdkInTheContainer_TheReviewerIsToldItCanVerifyByRunningAFocusedTest()",
    "dotnet|tests/CodeReviewDaemon.Sample.Tests/CodeReviewDaemon.Sample.Tests.csproj|CodeReviewDaemon.Sample.Tests.Orchestration.SandboxBuildToolingTests.AnUncancelledTimeoutProbing_IsIndeterminate_NotAFaultedReview()",
    "dotnet|tests/CodeReviewDaemon.Sample.Tests/CodeReviewDaemon.Sample.Tests.csproj|CodeReviewDaemon.Sample.Tests.Orchestration.SandboxBuildToolingTests.CallerRequestedCancellationDuringTheProbe_Propagates_RatherThanReadingAsAnUnknownSdk()",
    "dotnet|tests/CodeReviewDaemon.Sample.Tests/CodeReviewDaemon.Sample.Tests.csproj|CodeReviewDaemon.Sample.Tests.Orchestration.SandboxBuildToolingTests.NoSdkInTheContainer_TheReviewerIsToldSo_InsteadOfDiscoveringItByRunningDotnet()",
    "dotnet|tests/CodeReviewDaemon.Sample.Tests/CodeReviewDaemon.Sample.Tests.csproj|CodeReviewDaemon.Sample.Tests.Orchestration.SandboxBuildToolingTests.TheContainerIsProbedOncePerProcess_NotOncePerReview()",
    "dotnet|tests/CodeReviewDaemon.Sample.Tests/CodeReviewDaemon.Sample.Tests.csproj|CodeReviewDaemon.Sample.Tests.Orchestration.SandboxBuildToolingTests.TheProbeIsIndeterminateWhenItCannotRun_AndSaysSo_RatherThanClaimingTheSdkIsAbsent()",
    "dotnet|tests/CodeReviewDaemon.Sample.Tests/CodeReviewDaemon.Sample.Tests.csproj|CodeReviewDaemon.Sample.Tests.Orchestration.SentinelAuthorizationTests.A_first_ever_review_may_not_answer_that_nothing_changed()",
    "dotnet|tests/CodeReviewDaemon.Sample.Tests/CodeReviewDaemon.Sample.Tests.csproj|CodeReviewDaemon.Sample.Tests.Orchestration.SentinelAuthorizationTests.A_first_ever_review_that_only_opens_with_the_phrase_and_reports_findings_is_kept()",
    "dotnet|tests/CodeReviewDaemon.Sample.Tests/CodeReviewDaemon.Sample.Tests.csproj|CodeReviewDaemon.Sample.Tests.Orchestration.SentinelAuthorizationTests.A_genuine_re_review_may_still_answer_that_nothing_changed()",
    "dotnet|tests/CodeReviewDaemon.Sample.Tests/CodeReviewDaemon.Sample.Tests.csproj|CodeReviewDaemon.Sample.Tests.Orchestration.SentinelAuthorizationTests.A_prior_round_that_itself_answered_nothing_changed_does_not_authorize_another()",
    "dotnet|tests/CodeReviewDaemon.Sample.Tests/CodeReviewDaemon.Sample.Tests.csproj|CodeReviewDaemon.Sample.Tests.Orchestration.SentinelAuthorizationTests.A_prior_round_that_persisted_a_body_but_never_reached_the_reviewed_stage_does_not_authorize_it()",
    "dotnet|tests/CodeReviewDaemon.Sample.Tests/CodeReviewDaemon.Sample.Tests.csproj|CodeReviewDaemon.Sample.Tests.Orchestration.SentinelAuthorizationTests.A_prior_round_that_produced_no_prose_does_not_authorize_the_no_change_answer()",
    "dotnet|tests/CodeReviewDaemon.Sample.Tests/CodeReviewDaemon.Sample.Tests.csproj|CodeReviewDaemon.Sample.Tests.Orchestration.SentinelAuthorizationTests.A_prior_run_that_never_reviewed_does_not_authorize_the_no_change_answer()",
    "dotnet|tests/CodeReviewDaemon.Sample.Tests/CodeReviewDaemon.Sample.Tests.csproj|CodeReviewDaemon.Sample.Tests.Orchestration.SentinelAuthorizationTests.Consecutive_refusals_of_the_same_run_are_parked_rather_than_re_reviewed_every_poll()",
    "dotnet|tests/CodeReviewDaemon.Sample.Tests/CodeReviewDaemon.Sample.Tests.csproj|CodeReviewDaemon.Sample.Tests.Orchestration.SentinelAuthorizationTests.The_standing_check_counts_a_first_review_that_claimed_nothing_changed()",
    "dotnet|tests/CodeReviewDaemon.Sample.Tests/CodeReviewDaemon.Sample.Tests.csproj|CodeReviewDaemon.Sample.Tests.Orchestration.SentinelAuthorizationTests.The_standing_check_ignores_a_first_review_older_than_the_window()",
    "dotnet|tests/CodeReviewDaemon.Sample.Tests/CodeReviewDaemon.Sample.Tests.csproj|CodeReviewDaemon.Sample.Tests.Orchestration.SentinelAuthorizationTests.The_standing_check_ignores_a_later_rounds_sentinel()",
    "dotnet|tests/CodeReviewDaemon.Sample.Tests/CodeReviewDaemon.Sample.Tests.csproj|CodeReviewDaemon.Sample.Tests.Orchestration.WorkItemBriefRenderingTests.A_capped_item_list_says_how_many_it_dropped()",
    "dotnet|tests/CodeReviewDaemon.Sample.Tests/CodeReviewDaemon.Sample.Tests.csproj|CodeReviewDaemon.Sample.Tests.Orchestration.WorkItemBriefRenderingTests.A_failed_lookup_is_marked_and_reads_differently_from_no_linked_items()",
    "dotnet|tests/CodeReviewDaemon.Sample.Tests/CodeReviewDaemon.Sample.Tests.csproj|CodeReviewDaemon.Sample.Tests.Orchestration.WorkItemBriefRenderingTests.A_hostile_work_item_title_is_quoted_and_cannot_break_out_of_its_delimiter()",
    "dotnet|tests/CodeReviewDaemon.Sample.Tests/CodeReviewDaemon.Sample.Tests.csproj|CodeReviewDaemon.Sample.Tests.Orchestration.WorkItemBriefRenderingTests.A_lookup_nobody_attempted_renders_no_block_at_all()",
    "dotnet|tests/CodeReviewDaemon.Sample.Tests/CodeReviewDaemon.Sample.Tests.csproj|CodeReviewDaemon.Sample.Tests.Orchestration.WorkItemBriefRenderingTests.A_pull_request_with_no_linked_items_says_so_explicitly()",
    "dotnet|tests/CodeReviewDaemon.Sample.Tests/CodeReviewDaemon.Sample.Tests.csproj|CodeReviewDaemon.Sample.Tests.Orchestration.WorkItemBriefRenderingTests.A_relation_cycle_terminates_rather_than_walking_forever()",
    "dotnet|tests/CodeReviewDaemon.Sample.Tests/CodeReviewDaemon.Sample.Tests.csproj|CodeReviewDaemon.Sample.Tests.Orchestration.WorkItemBriefRenderingTests.A_repo_with_no_project_is_unavailable_without_a_request_being_made()",
    "dotnet|tests/CodeReviewDaemon.Sample.Tests/CodeReviewDaemon.Sample.Tests.csproj|CodeReviewDaemon.Sample.Tests.Orchestration.WorkItemBriefRenderingTests.A_tracker_field_carrying_line_endings_cannot_forge_an_extra_entry(string)",
    "dotnet|tests/CodeReviewDaemon.Sample.Tests/CodeReviewDaemon.Sample.Tests.csproj|CodeReviewDaemon.Sample.Tests.Orchestration.WorkItemBriefRenderingTests.An_unreadable_ancestry_level_is_reported_rather_than_rendered_as_a_complete_chain()",
    "dotnet|tests/CodeReviewDaemon.Sample.Tests/CodeReviewDaemon.Sample.Tests.csproj|CodeReviewDaemon.Sample.Tests.Orchestration.WorkItemBriefRenderingTests.Linked_items_render_with_the_ancestry_chain_up_to_the_epic()",
    "dotnet|tests/CodeReviewDaemon.Sample.Tests/CodeReviewDaemon.Sample.Tests.csproj|CodeReviewDaemon.Sample.Tests.Orchestration.WorkItemBriefRenderingTests.The_failed_arms_disclosure_survives_the_infra_narration_filter()",
    "dotnet|tests/CodeReviewDaemon.Sample.Tests/CodeReviewDaemon.Sample.Tests.csproj|CodeReviewDaemon.Sample.Tests.Orchestration.WorkItemBriefRenderingTests.The_parent_walk_stops_at_the_depth_cap_and_says_the_chain_may_continue()",
    "dotnet|tests/CodeReviewDaemon.Sample.Tests/CodeReviewDaemon.Sample.Tests.csproj|CodeReviewDaemon.Sample.Tests.Scenarios.AtCloseExtractionSeamTests.Combine_commits_a_write_even_when_the_other_pass_failed_and_names_the_dropped_pass()",
    "dotnet|tests/CodeReviewDaemon.Sample.Tests/CodeReviewDaemon.Sample.Tests.csproj|CodeReviewDaemon.Sample.Tests.Scenarios.AtCloseExtractionSeamTests.Combine_reports_both_writes_as_one_write_without_dropping_anything()",
    "dotnet|tests/CodeReviewDaemon.Sample.Tests/CodeReviewDaemon.Sample.Tests.csproj|CodeReviewDaemon.Sample.Tests.Scenarios.AtCloseExtractionSeamTests.Combine_reports_declined_only_when_both_passes_declined()",
    "dotnet|tests/CodeReviewDaemon.Sample.Tests/CodeReviewDaemon.Sample.Tests.csproj|CodeReviewDaemon.Sample.Tests.Scenarios.AtCloseExtractionSeamTests.Combine_reports_failed_when_neither_wrote_and_either_failed(bool,bool)",
    "dotnet|tests/CodeReviewDaemon.Sample.Tests/CodeReviewDaemon.Sample.Tests.csproj|CodeReviewDaemon.Sample.Tests.Scenarios.AtCloseExtractionSeamTests.Combine_reports_the_feedback_write_when_knowledge_declined()",
    "dotnet|tests/CodeReviewDaemon.Sample.Tests/CodeReviewDaemon.Sample.Tests.csproj|CodeReviewDaemon.Sample.Tests.Scenarios.AtCloseExtractionSeamTests.Combine_reports_the_knowledge_write()",
    "dotnet|tests/CodeReviewDaemon.Sample.Tests/CodeReviewDaemon.Sample.Tests.csproj|CodeReviewDaemon.Sample.Tests.Scenarios.DaemonAgentFactoryTests.CreateJudgeProfile_has_a_stable_id_and_gating()",
    "dotnet|tests/CodeReviewDaemon.Sample.Tests/CodeReviewDaemon.Sample.Tests.csproj|CodeReviewDaemon.Sample.Tests.Scenarios.DaemonAgentFactoryTests.CreateKnowledgeExtractionProfile_carries_the_gate_and_marker_contract()",
    "dotnet|tests/CodeReviewDaemon.Sample.Tests/CodeReviewDaemon.Sample.Tests.csproj|CodeReviewDaemon.Sample.Tests.Scenarios.DaemonAgentFactoryTests.CreateReviewFeedbackExtractionProfile_carries_the_gate_and_record_contract()",
    "dotnet|tests/CodeReviewDaemon.Sample.Tests/CodeReviewDaemon.Sample.Tests.csproj|CodeReviewDaemon.Sample.Tests.Scenarios.DaemonAgentFactoryTests.CreateReviewProfile_defaults_the_bot_name_when_no_variables_are_supplied()",
    "dotnet|tests/CodeReviewDaemon.Sample.Tests/CodeReviewDaemon.Sample.Tests.csproj|CodeReviewDaemon.Sample.Tests.Scenarios.DaemonAgentFactoryTests.CreateReviewProfile_defers_delivery_to_the_synthesis_turn_instead_of_banning_it_outright()",
    "dotnet|tests/CodeReviewDaemon.Sample.Tests/CodeReviewDaemon.Sample.Tests.csproj|CodeReviewDaemon.Sample.Tests.Scenarios.DaemonAgentFactoryTests.CreateReviewProfile_grants_no_built_in_tools_and_defers_the_mcp_allow_list()",
    "dotnet|tests/CodeReviewDaemon.Sample.Tests/CodeReviewDaemon.Sample.Tests.csproj|CodeReviewDaemon.Sample.Tests.Scenarios.DaemonAgentFactoryTests.CreateReviewProfile_has_stable_identity_and_a_system_prompt()",
    "dotnet|tests/CodeReviewDaemon.Sample.Tests/CodeReviewDaemon.Sample.Tests.csproj|CodeReviewDaemon.Sample.Tests.Scenarios.DaemonAgentFactoryTests.CreateReviewProfile_is_deterministic()",
    "dotnet|tests/CodeReviewDaemon.Sample.Tests/CodeReviewDaemon.Sample.Tests.csproj|CodeReviewDaemon.Sample.Tests.Scenarios.DaemonAgentFactoryTests.CreateReviewProfile_renders_a_collect_only_turn_even_when_the_caller_asks_to_post()",
    "dotnet|tests/CodeReviewDaemon.Sample.Tests/CodeReviewDaemon.Sample.Tests.csproj|CodeReviewDaemon.Sample.Tests.Scenarios.DaemonAgentFactoryTests.CreateReviewProfile_with_variables_omits_rereview_section_on_the_first_review()",
    "dotnet|tests/CodeReviewDaemon.Sample.Tests/CodeReviewDaemon.Sample.Tests.csproj|CodeReviewDaemon.Sample.Tests.Scenarios.DaemonAgentFactoryTests.CreateReviewProfile_with_variables_omits_store_and_notes_sentences_when_absent()",
    "dotnet|tests/CodeReviewDaemon.Sample.Tests/CodeReviewDaemon.Sample.Tests.csproj|CodeReviewDaemon.Sample.Tests.Scenarios.DaemonAgentFactoryTests.CreateReviewProfile_with_variables_renders_the_bot_name_into_the_identity_and_self_reference()",
    "dotnet|tests/CodeReviewDaemon.Sample.Tests/CodeReviewDaemon.Sample.Tests.csproj|CodeReviewDaemon.Sample.Tests.Scenarios.DaemonAgentFactoryTests.CreateReviewProfile_with_variables_renders_the_concrete_workspace_layout()",
    "dotnet|tests/CodeReviewDaemon.Sample.Tests/CodeReviewDaemon.Sample.Tests.csproj|CodeReviewDaemon.Sample.Tests.Scenarios.DaemonAgentFactoryTests.CreateReviewProfile_with_variables_renders_the_rereview_section()",
    "dotnet|tests/CodeReviewDaemon.Sample.Tests/CodeReviewDaemon.Sample.Tests.csproj|CodeReviewDaemon.Sample.Tests.Scenarios.DaemonAgentFactoryTests.CreateSynthesisPrompt_carries_the_ado_posting_contract_on_an_ado_run()",
    "dotnet|tests/CodeReviewDaemon.Sample.Tests/CodeReviewDaemon.Sample.Tests.csproj|CodeReviewDaemon.Sample.Tests.Scenarios.DaemonAgentFactoryTests.CreateSynthesisPrompt_carries_the_batched_github_posting_contract_when_posting_is_enabled()",
    "dotnet|tests/CodeReviewDaemon.Sample.Tests/CodeReviewDaemon.Sample.Tests.csproj|CodeReviewDaemon.Sample.Tests.Scenarios.DaemonAgentFactoryTests.CreateSynthesisPrompt_never_says_an_earlier_turn_already_posted()",
    "dotnet|tests/CodeReviewDaemon.Sample.Tests/CodeReviewDaemon.Sample.Tests.csproj|CodeReviewDaemon.Sample.Tests.Scenarios.DaemonAgentFactoryTests.CreateSynthesisPrompt_omits_the_posting_contract_when_delivery_is_the_daemons_job()",
    "dotnet|tests/CodeReviewDaemon.Sample.Tests/CodeReviewDaemon.Sample.Tests.csproj|CodeReviewDaemon.Sample.Tests.Scenarios.DaemonAgentFactoryTests.CreateSynthesisPrompt_omits_the_signature_rule_when_the_agent_posts_nothing()",
    "dotnet|tests/CodeReviewDaemon.Sample.Tests/CodeReviewDaemon.Sample.Tests.csproj|CodeReviewDaemon.Sample.Tests.Scenarios.DaemonAgentFactoryTests.CreateSynthesisPrompt_signs_every_ado_comment_it_tells_the_agent_to_post()",
    "dotnet|tests/CodeReviewDaemon.Sample.Tests/CodeReviewDaemon.Sample.Tests.csproj|CodeReviewDaemon.Sample.Tests.Scenarios.DaemonAgentFactoryTests.CreateSynthesisPrompt_signs_every_github_comment_it_tells_the_agent_to_post()",
    "dotnet|tests/CodeReviewDaemon.Sample.Tests/CodeReviewDaemon.Sample.Tests.csproj|CodeReviewDaemon.Sample.Tests.Scenarios.DaemonAgentFactoryTests.CreateSynthesisPrompt_signs_with_the_configured_name_not_a_hardcoded_one()",
    "dotnet|tests/CodeReviewDaemon.Sample.Tests/CodeReviewDaemon.Sample.Tests.csproj|CodeReviewDaemon.Sample.Tests.Scenarios.DaemonAgentFactoryTests.CreateVariantProfile_carries_the_variant_prompt_and_keeps_the_same_tool_gating()",
    "dotnet|tests/CodeReviewDaemon.Sample.Tests/CodeReviewDaemon.Sample.Tests.csproj|CodeReviewDaemon.Sample.Tests.Scenarios.DaemonAgentFactoryTests.CreateVariantProfile_rejects_a_blank_prompt()",
    "dotnet|tests/CodeReviewDaemon.Sample.Tests/CodeReviewDaemon.Sample.Tests.csproj|CodeReviewDaemon.Sample.Tests.Scenarios.DaemonAgentFactoryTests.CreateVariantProfile_with_variables_renders_the_variant_prompt_through_scriban()",
    "dotnet|tests/CodeReviewDaemon.Sample.Tests/CodeReviewDaemon.Sample.Tests.csproj|CodeReviewDaemon.Sample.Tests.Scenarios.DaemonAgentFactoryTests.ReviewProfile_Prompt_EncodesTheFourReviewRequirements()",
    "dotnet|tests/CodeReviewDaemon.Sample.Tests/CodeReviewDaemon.Sample.Tests.csproj|CodeReviewDaemon.Sample.Tests.Scenarios.DaemonAgentFactoryTests.ReviewProfile_Prompt_GroundsViaReadByPathAndAvoidsRootGlob()",
    "dotnet|tests/CodeReviewDaemon.Sample.Tests/CodeReviewDaemon.Sample.Tests.csproj|CodeReviewDaemon.Sample.Tests.Scenarios.DaemonAgentFactoryTests.ReviewProfile_Prompt_InstructsConsultingTheKnowledgeBase()",
    "dotnet|tests/CodeReviewDaemon.Sample.Tests/CodeReviewDaemon.Sample.Tests.csproj|CodeReviewDaemon.Sample.Tests.Scenarios.DaemonAgentFactoryTests.ReviewProfile_Prompt_InstructsSkillSubAgentsAndInjectionSafety()",
    "dotnet|tests/CodeReviewDaemon.Sample.Tests/CodeReviewDaemon.Sample.Tests.csproj|CodeReviewDaemon.Sample.Tests.Scenarios.DaemonAgentFactoryTests.ReviewProfile_Prompt_RequiresHandingKnowledgeBasePathsToEverySubAgent()",
    "dotnet|tests/CodeReviewDaemon.Sample.Tests/CodeReviewDaemon.Sample.Tests.csproj|CodeReviewDaemon.Sample.Tests.Scenarios.DaemonAgentFactoryTests.ReviewProfile_Prompt_points_the_reviewer_at_the_work_item_block_the_daemon_prepends()",
    "dotnet|tests/CodeReviewDaemon.Sample.Tests/CodeReviewDaemon.Sample.Tests.csproj|CodeReviewDaemon.Sample.Tests.Scenarios.DaemonPromptUrlEncodingTests.A_separator_in_a_repo_name_cannot_open_a_new_url_path_segment()",
    "dotnet|tests/CodeReviewDaemon.Sample.Tests/CodeReviewDaemon.Sample.Tests.csproj|CodeReviewDaemon.Sample.Tests.Scenarios.DaemonPromptUrlEncodingTests.Is_ado_uses_the_shared_provider_classifier(string,bool)",
    "dotnet|tests/CodeReviewDaemon.Sample.Tests/CodeReviewDaemon.Sample.Tests.csproj|CodeReviewDaemon.Sample.Tests.Scenarios.DaemonPromptUrlEncodingTests.Ordinary_ado_names_are_unchanged_by_the_encoding()",
    "dotnet|tests/CodeReviewDaemon.Sample.Tests/CodeReviewDaemon.Sample.Tests.csproj|CodeReviewDaemon.Sample.Tests.Scenarios.DaemonPromptUrlEncodingTests.The_ado_url_identity_variables_are_url_encoded_path_segments()",
    "dotnet|tests/CodeReviewDaemon.Sample.Tests/CodeReviewDaemon.Sample.Tests.csproj|CodeReviewDaemon.Sample.Tests.Scenarios.DaemonPromptUrlEncodingTests.The_github_url_identity_variables_are_url_encoded_path_segments()",
    "dotnet|tests/CodeReviewDaemon.Sample.Tests/CodeReviewDaemon.Sample.Tests.csproj|CodeReviewDaemon.Sample.Tests.Scenarios.DaemonPromptUrlEncodingTests.The_rendered_ado_posting_url_is_a_single_shell_safe_token()",
    "dotnet|tests/CodeReviewDaemon.Sample.Tests/CodeReviewDaemon.Sample.Tests.csproj|CodeReviewDaemon.Sample.Tests.Scenarios.DaemonPromptUrlEncodingTests.The_rendered_github_posting_url_is_a_single_shell_safe_token()",
    "dotnet|tests/CodeReviewDaemon.Sample.Tests/CodeReviewDaemon.Sample.Tests.csproj|CodeReviewDaemon.Sample.Tests.Scenarios.DaemonReviewStageExecutorTests.An_azure_devops_run_maps_to_the_ado_provider_and_publisher()",
    "dotnet|tests/CodeReviewDaemon.Sample.Tests/CodeReviewDaemon.Sample.Tests.csproj|CodeReviewDaemon.Sample.Tests.Scenarios.DaemonReviewStageExecutorTests.ContextArtifactSchemaVersion_is_pinned_to_3()",
    "dotnet|tests/CodeReviewDaemon.Sample.Tests/CodeReviewDaemon.Sample.Tests.csproj|CodeReviewDaemon.Sample.Tests.Scenarios.DaemonReviewStageExecutorTests.ContextReady_caps_an_oversized_diff_in_the_persisted_artifact()",
    "dotnet|tests/CodeReviewDaemon.Sample.Tests/CodeReviewDaemon.Sample.Tests.csproj|CodeReviewDaemon.Sample.Tests.Scenarios.DaemonReviewStageExecutorTests.ContextReady_caps_the_changed_paths_listing_on_a_record_boundary_not_character_exact()",
    "dotnet|tests/CodeReviewDaemon.Sample.Tests/CodeReviewDaemon.Sample.Tests.csproj|CodeReviewDaemon.Sample.Tests.Scenarios.DaemonReviewStageExecutorTests.ContextReady_caps_the_file_manifest_on_a_record_boundary_not_character_exact()",
    "dotnet|tests/CodeReviewDaemon.Sample.Tests/CodeReviewDaemon.Sample.Tests.csproj|CodeReviewDaemon.Sample.Tests.Scenarios.DaemonReviewStageExecutorTests.ContextReady_checks_out_the_pr_head_so_reads_reflect_the_proposed_code()",
    "dotnet|tests/CodeReviewDaemon.Sample.Tests/CodeReviewDaemon.Sample.Tests.csproj|CodeReviewDaemon.Sample.Tests.Scenarios.DaemonReviewStageExecutorTests.ContextReady_does_not_reuse_a_persisted_artifact_at_an_old_schema_version()",
    "dotnet|tests/CodeReviewDaemon.Sample.Tests/CodeReviewDaemon.Sample.Tests.csproj|CodeReviewDaemon.Sample.Tests.Scenarios.DaemonReviewStageExecutorTests.ContextReady_does_not_reuse_the_persisted_artifact_for_a_different_base()",
    "dotnet|tests/CodeReviewDaemon.Sample.Tests/CodeReviewDaemon.Sample.Tests.csproj|CodeReviewDaemon.Sample.Tests.Scenarios.DaemonReviewStageExecutorTests.ContextReady_does_not_reuse_the_persisted_artifact_for_a_different_head()",
    "dotnet|tests/CodeReviewDaemon.Sample.Tests/CodeReviewDaemon.Sample.Tests.csproj|CodeReviewDaemon.Sample.Tests.Scenarios.DaemonReviewStageExecutorTests.ContextReady_falls_back_to_single_repo_when_the_store_lacks_the_reviewed_submodule()",
    "dotnet|tests/CodeReviewDaemon.Sample.Tests/CodeReviewDaemon.Sample.Tests.csproj|CodeReviewDaemon.Sample.Tests.Scenarios.DaemonReviewStageExecutorTests.ContextReady_fetches_the_diff_and_persists_a_context_artifact()",
    "dotnet|tests/CodeReviewDaemon.Sample.Tests/CodeReviewDaemon.Sample.Tests.csproj|CodeReviewDaemon.Sample.Tests.Scenarios.DaemonReviewStageExecutorTests.ContextReady_fetches_the_target_repo_and_diffs_the_target_checkout_not_reviewbot()",
    "dotnet|tests/CodeReviewDaemon.Sample.Tests/CodeReviewDaemon.Sample.Tests.csproj|CodeReviewDaemon.Sample.Tests.Scenarios.DaemonReviewStageExecutorTests.ContextReady_omits_the_merge_base_sha_when_deepening_fails()",
    "dotnet|tests/CodeReviewDaemon.Sample.Tests/CodeReviewDaemon.Sample.Tests.csproj|CodeReviewDaemon.Sample.Tests.Scenarios.DaemonReviewStageExecutorTests.ContextReady_omits_the_merge_base_sha_when_the_depth_ceiling_is_reached()",
    "dotnet|tests/CodeReviewDaemon.Sample.Tests/CodeReviewDaemon.Sample.Tests.csproj|CodeReviewDaemon.Sample.Tests.Scenarios.DaemonReviewStageExecutorTests.ContextReady_omits_the_merge_base_sha_when_the_probe_is_indeterminate()",
    "dotnet|tests/CodeReviewDaemon.Sample.Tests/CodeReviewDaemon.Sample.Tests.csproj|CodeReviewDaemon.Sample.Tests.Scenarios.DaemonReviewStageExecutorTests.ContextReady_persists_a_file_manifest_from_git_ls_files()",
    "dotnet|tests/CodeReviewDaemon.Sample.Tests/CodeReviewDaemon.Sample.Tests.csproj|CodeReviewDaemon.Sample.Tests.Scenarios.DaemonReviewStageExecutorTests.ContextReady_persists_changed_paths_with_filename_whitespace_intact()",
    "dotnet|tests/CodeReviewDaemon.Sample.Tests/CodeReviewDaemon.Sample.Tests.csproj|CodeReviewDaemon.Sample.Tests.Scenarios.DaemonReviewStageExecutorTests.ContextReady_persists_one_uncomparable_artifact_on_the_direct_path_when_histories_are_unrelated()",
    "dotnet|tests/CodeReviewDaemon.Sample.Tests/CodeReviewDaemon.Sample.Tests.csproj|CodeReviewDaemon.Sample.Tests.Scenarios.DaemonReviewStageExecutorTests.ContextReady_resolves_the_merge_base_immediately_without_deepening_when_it_is_already_reachable()",
    "dotnet|tests/CodeReviewDaemon.Sample.Tests/CodeReviewDaemon.Sample.Tests.csproj|CodeReviewDaemon.Sample.Tests.Scenarios.DaemonReviewStageExecutorTests.ContextReady_throws_and_persists_nothing_when_the_diff_fetch_fails()",
    "dotnet|tests/CodeReviewDaemon.Sample.Tests/CodeReviewDaemon.Sample.Tests.csproj|CodeReviewDaemon.Sample.Tests.Scenarios.DaemonReviewStageExecutorTests.ContextReady_uses_the_cross_repo_store_when_the_reviewed_repo_is_a_submodule()",
    "dotnet|tests/CodeReviewDaemon.Sample.Tests/CodeReviewDaemon.Sample.Tests.csproj|CodeReviewDaemon.Sample.Tests.Scenarios.DaemonReviewStageExecutorTests.ContextReady_walks_target_submodules_under_the_per_run_policy_and_refuses_off_allowlist()",
    "dotnet|tests/CodeReviewDaemon.Sample.Tests/CodeReviewDaemon.Sample.Tests.csproj|CodeReviewDaemon.Sample.Tests.Scenarios.DaemonReviewStageExecutorTests.EnableABVariants_also_persists_a_b_variant_review_artifact()",
    "dotnet|tests/CodeReviewDaemon.Sample.Tests/CodeReviewDaemon.Sample.Tests.csproj|CodeReviewDaemon.Sample.Tests.Scenarios.DaemonReviewStageExecutorTests.Judged_by_an_unrecorded_model_leaves_the_self_preference_relation_unknown()",
    "dotnet|tests/CodeReviewDaemon.Sample.Tests/CodeReviewDaemon.Sample.Tests.csproj|CodeReviewDaemon.Sample.Tests.Scenarios.DaemonReviewStageExecutorTests.Judged_persists_a_judge_artifact_when_enabled()",
    "dotnet|tests/CodeReviewDaemon.Sample.Tests/CodeReviewDaemon.Sample.Tests.csproj|CodeReviewDaemon.Sample.Tests.Scenarios.DaemonReviewStageExecutorTests.Judged_records_the_model_the_transport_resolved_not_the_one_that_was_requested()",
    "dotnet|tests/CodeReviewDaemon.Sample.Tests/CodeReviewDaemon.Sample.Tests.csproj|CodeReviewDaemon.Sample.Tests.Scenarios.DaemonReviewStageExecutorTests.Judged_runs_on_the_configured_judge_model_rather_than_the_reviewers()",
    "dotnet|tests/CodeReviewDaemon.Sample.Tests/CodeReviewDaemon.Sample.Tests.csproj|CodeReviewDaemon.Sample.Tests.Scenarios.DaemonReviewStageExecutorTests.Judged_skips_the_judge_artifact_when_the_flag_is_off()",
    "dotnet|tests/CodeReviewDaemon.Sample.Tests/CodeReviewDaemon.Sample.Tests.csproj|CodeReviewDaemon.Sample.Tests.Scenarios.DaemonReviewStageExecutorTests.Judged_without_a_configured_judge_model_grades_on_the_reviewers_and_records_it()",
    "dotnet|tests/CodeReviewDaemon.Sample.Tests/CodeReviewDaemon.Sample.Tests.csproj|CodeReviewDaemon.Sample.Tests.Scenarios.DaemonReviewStageExecutorTests.MergeBaseResolver_produces_byte_identical_resolutions_across_two_reads_of_the_same_scripted_head()",
    "dotnet|tests/CodeReviewDaemon.Sample.Tests/CodeReviewDaemon.Sample.Tests.csproj|CodeReviewDaemon.Sample.Tests.Scenarios.DaemonReviewStageExecutorTests.Posted_appends_the_s2s_deep_link_once_under_the_bot_prefix_for_every_provider(string)",
    "dotnet|tests/CodeReviewDaemon.Sample.Tests/CodeReviewDaemon.Sample.Tests.csproj|CodeReviewDaemon.Sample.Tests.Scenarios.DaemonReviewStageExecutorTests.Posted_clones_and_validates_the_reviewbot_checkout_before_pushing()",
    "dotnet|tests/CodeReviewDaemon.Sample.Tests/CodeReviewDaemon.Sample.Tests.csproj|CodeReviewDaemon.Sample.Tests.Scenarios.DaemonReviewStageExecutorTests.Posted_commits_the_finding_disposition_reconciliation_on_the_host_retention_gate_too()",
    "dotnet|tests/CodeReviewDaemon.Sample.Tests/CodeReviewDaemon.Sample.Tests.csproj|CodeReviewDaemon.Sample.Tests.Scenarios.DaemonReviewStageExecutorTests.Posted_completes_a_post_mode_no_new_findings_review_without_posting_anything(string)",
    "dotnet|tests/CodeReviewDaemon.Sample.Tests/CodeReviewDaemon.Sample.Tests.csproj|CodeReviewDaemon.Sample.Tests.Scenarios.DaemonReviewStageExecutorTests.Posted_completes_a_post_mode_review_that_actually_reached_the_pr(string)",
    "dotnet|tests/CodeReviewDaemon.Sample.Tests/CodeReviewDaemon.Sample.Tests.csproj|CodeReviewDaemon.Sample.Tests.Scenarios.DaemonReviewStageExecutorTests.Posted_completes_a_post_mode_run_as_collect_only_when_posting_is_switched_off(string)",
    "dotnet|tests/CodeReviewDaemon.Sample.Tests/CodeReviewDaemon.Sample.Tests.csproj|CodeReviewDaemon.Sample.Tests.Scenarios.DaemonReviewStageExecutorTests.Posted_delivers_the_review_to_the_pr_for_every_provider_when_authorized(string)",
    "dotnet|tests/CodeReviewDaemon.Sample.Tests/CodeReviewDaemon.Sample.Tests.csproj|CodeReviewDaemon.Sample.Tests.Scenarios.DaemonReviewStageExecutorTests.Posted_does_not_host_post_the_no_new_findings_sentinel()",
    "dotnet|tests/CodeReviewDaemon.Sample.Tests/CodeReviewDaemon.Sample.Tests.csproj|CodeReviewDaemon.Sample.Tests.Scenarios.DaemonReviewStageExecutorTests.Posted_does_not_post_a_comment_when_the_review_is_empty()",
    "dotnet|tests/CodeReviewDaemon.Sample.Tests/CodeReviewDaemon.Sample.Tests.csproj|CodeReviewDaemon.Sample.Tests.Scenarios.DaemonReviewStageExecutorTests.Posted_does_not_post_an_empty_review_for_any_provider(string)",
    "dotnet|tests/CodeReviewDaemon.Sample.Tests/CodeReviewDaemon.Sample.Tests.csproj|CodeReviewDaemon.Sample.Tests.Scenarios.DaemonReviewStageExecutorTests.Posted_does_not_post_when_comment_posting_is_disabled(string)",
    "dotnet|tests/CodeReviewDaemon.Sample.Tests/CodeReviewDaemon.Sample.Tests.csproj|CodeReviewDaemon.Sample.Tests.Scenarios.DaemonReviewStageExecutorTests.Posted_fails_fast_when_the_reviewbot_checkout_is_malformed()",
    "dotnet|tests/CodeReviewDaemon.Sample.Tests/CodeReviewDaemon.Sample.Tests.csproj|CodeReviewDaemon.Sample.Tests.Scenarios.DaemonReviewStageExecutorTests.Posted_filters_infra_narration_on_the_deep_link_profile_too()",
    "dotnet|tests/CodeReviewDaemon.Sample.Tests/CodeReviewDaemon.Sample.Tests.csproj|CodeReviewDaemon.Sample.Tests.Scenarios.DaemonReviewStageExecutorTests.Posted_posts_nothing_when_the_review_is_entirely_infra_narration_but_still_tells_the_operator()",
    "dotnet|tests/CodeReviewDaemon.Sample.Tests/CodeReviewDaemon.Sample.Tests.csproj|CodeReviewDaemon.Sample.Tests.Scenarios.DaemonReviewStageExecutorTests.Posted_prefixes_the_posted_comment_with_the_configured_bot_name()",
    "dotnet|tests/CodeReviewDaemon.Sample.Tests/CodeReviewDaemon.Sample.Tests.csproj|CodeReviewDaemon.Sample.Tests.Scenarios.DaemonReviewStageExecutorTests.Posted_publishes_the_review_artifacts_to_the_reviewbot_repo_when_configured()",
    "dotnet|tests/CodeReviewDaemon.Sample.Tests/CodeReviewDaemon.Sample.Tests.csproj|CodeReviewDaemon.Sample.Tests.Scenarios.DaemonReviewStageExecutorTests.Posted_records_GitSyncFailed_and_keeps_the_review_branch_when_the_push_fails()",
    "dotnet|tests/CodeReviewDaemon.Sample.Tests/CodeReviewDaemon.Sample.Tests.csproj|CodeReviewDaemon.Sample.Tests.Scenarios.DaemonReviewStageExecutorTests.Posted_rewrites_sandbox_tooling_narration_and_moves_posting_state_narration_to_the_operator_log()",
    "dotnet|tests/CodeReviewDaemon.Sample.Tests/CodeReviewDaemon.Sample.Tests.csproj|CodeReviewDaemon.Sample.Tests.Scenarios.DaemonReviewStageExecutorTests.Posted_skips_reviewbot_retention_when_no_repo_is_configured()",
    "dotnet|tests/CodeReviewDaemon.Sample.Tests/CodeReviewDaemon.Sample.Tests.csproj|CodeReviewDaemon.Sample.Tests.Scenarios.DaemonReviewStageExecutorTests.Posted_stays_retryable_when_an_authorized_post_replays_a_row_that_proves_no_comment(string)",
    "dotnet|tests/CodeReviewDaemon.Sample.Tests/CodeReviewDaemon.Sample.Tests.csproj|CodeReviewDaemon.Sample.Tests.Scenarios.DaemonReviewStageExecutorTests.Posted_throws_when_no_publisher_matches_the_provider()",
    "dotnet|tests/CodeReviewDaemon.Sample.Tests/CodeReviewDaemon.Sample.Tests.csproj|CodeReviewDaemon.Sample.Tests.Scenarios.DaemonReviewStageExecutorTests.ReviewArtifactPayload_deserializes_CommentFetch_as_null_when_the_field_is_absent()",
    "dotnet|tests/CodeReviewDaemon.Sample.Tests/CodeReviewDaemon.Sample.Tests.csproj|CodeReviewDaemon.Sample.Tests.Scenarios.DaemonReviewStageExecutorTests.Reviewed_blames_the_payload_and_not_the_store_when_a_checkpoint_reads_as_nothing()",
    "dotnet|tests/CodeReviewDaemon.Sample.Tests/CodeReviewDaemon.Sample.Tests.csproj|CodeReviewDaemon.Sample.Tests.Scenarios.DaemonReviewStageExecutorTests.Reviewed_checkpoints_the_accepted_synthesis_input_against_the_conversation_it_ran_on()",
    "dotnet|tests/CodeReviewDaemon.Sample.Tests/CodeReviewDaemon.Sample.Tests.csproj|CodeReviewDaemon.Sample.Tests.Scenarios.DaemonReviewStageExecutorTests.Reviewed_checkpoints_the_hosted_conversation_the_instant_it_is_minted()",
    "dotnet|tests/CodeReviewDaemon.Sample.Tests/CodeReviewDaemon.Sample.Tests.csproj|CodeReviewDaemon.Sample.Tests.Scenarios.DaemonReviewStageExecutorTests.Reviewed_clamps_a_resumed_deadline_to_the_configured_maximum()",
    "dotnet|tests/CodeReviewDaemon.Sample.Tests/CodeReviewDaemon.Sample.Tests.csproj|CodeReviewDaemon.Sample.Tests.Scenarios.DaemonReviewStageExecutorTests.Reviewed_counts_records_as_records_and_entries_as_entries_over_a_doubled_index()",
    "dotnet|tests/CodeReviewDaemon.Sample.Tests/CodeReviewDaemon.Sample.Tests.csproj|CodeReviewDaemon.Sample.Tests.Scenarios.DaemonReviewStageExecutorTests.Reviewed_degrades_and_does_not_fail_when_the_feedback_record_read_throws()",
    "dotnet|tests/CodeReviewDaemon.Sample.Tests/CodeReviewDaemon.Sample.Tests.csproj|CodeReviewDaemon.Sample.Tests.Scenarios.DaemonReviewStageExecutorTests.Reviewed_degrades_and_does_not_fail_when_the_knowledge_base_read_throws()",
    "dotnet|tests/CodeReviewDaemon.Sample.Tests/CodeReviewDaemon.Sample.Tests.csproj|CodeReviewDaemon.Sample.Tests.Scenarios.DaemonReviewStageExecutorTests.Reviewed_diff_only_path_uses_the_configured_review_effort()",
    "dotnet|tests/CodeReviewDaemon.Sample.Tests/CodeReviewDaemon.Sample.Tests.csproj|CodeReviewDaemon.Sample.Tests.Scenarios.DaemonReviewStageExecutorTests.Reviewed_discards_a_checkpoint_whose_budget_already_expired_and_starts_a_fresh_lifecycle()",
    "dotnet|tests/CodeReviewDaemon.Sample.Tests/CodeReviewDaemon.Sample.Tests.csproj|CodeReviewDaemon.Sample.Tests.Scenarios.DaemonReviewStageExecutorTests.Reviewed_discards_a_checkpoint_whose_lifecycle_identity_no_longer_matches(string)",
    "dotnet|tests/CodeReviewDaemon.Sample.Tests/CodeReviewDaemon.Sample.Tests.csproj|CodeReviewDaemon.Sample.Tests.Scenarios.DaemonReviewStageExecutorTests.Reviewed_distinguishes_a_pull_request_with_no_work_items_from_a_lookup_that_failed()",
    "dotnet|tests/CodeReviewDaemon.Sample.Tests/CodeReviewDaemon.Sample.Tests.csproj|CodeReviewDaemon.Sample.Tests.Scenarios.DaemonReviewStageExecutorTests.Reviewed_does_not_claim_truncation_for_a_small_torn_index()",
    "dotnet|tests/CodeReviewDaemon.Sample.Tests/CodeReviewDaemon.Sample.Tests.csproj|CodeReviewDaemon.Sample.Tests.Scenarios.DaemonReviewStageExecutorTests.Reviewed_drives_the_provisional_turn_then_an_authoritative_synthesis_turn_on_one_agent()",
    "dotnet|tests/CodeReviewDaemon.Sample.Tests/CodeReviewDaemon.Sample.Tests.csproj|CodeReviewDaemon.Sample.Tests.Scenarios.DaemonReviewStageExecutorTests.Reviewed_fails_with_a_barrier_deadline_and_persists_no_review_when_the_resumed_budget_runs_out()",
    "dotnet|tests/CodeReviewDaemon.Sample.Tests/CodeReviewDaemon.Sample.Tests.csproj|CodeReviewDaemon.Sample.Tests.Scenarios.DaemonReviewStageExecutorTests.Reviewed_ignores_a_synthesis_input_accepted_on_a_different_conversation()",
    "dotnet|tests/CodeReviewDaemon.Sample.Tests/CodeReviewDaemon.Sample.Tests.csproj|CodeReviewDaemon.Sample.Tests.Scenarios.DaemonReviewStageExecutorTests.Reviewed_injects_no_feedback_for_a_first_time_author()",
    "dotnet|tests/CodeReviewDaemon.Sample.Tests/CodeReviewDaemon.Sample.Tests.csproj|CodeReviewDaemon.Sample.Tests.Scenarios.DaemonReviewStageExecutorTests.Reviewed_injects_no_feedback_when_no_developer_is_addressable(string?)",
    "dotnet|tests/CodeReviewDaemon.Sample.Tests/CodeReviewDaemon.Sample.Tests.csproj|CodeReviewDaemon.Sample.Tests.Scenarios.DaemonReviewStageExecutorTests.Reviewed_injects_no_feedback_when_the_feature_is_disabled()",
    "dotnet|tests/CodeReviewDaemon.Sample.Tests/CodeReviewDaemon.Sample.Tests.csproj|CodeReviewDaemon.Sample.Tests.Scenarios.DaemonReviewStageExecutorTests.Reviewed_input_reflects_the_store_layout_and_contracts()",
    "dotnet|tests/CodeReviewDaemon.Sample.Tests/CodeReviewDaemon.Sample.Tests.csproj|CodeReviewDaemon.Sample.Tests.Scenarios.DaemonReviewStageExecutorTests.Reviewed_keeps_a_knowledge_entry_whose_title_links_outside_the_knowledge_base()",
    "dotnet|tests/CodeReviewDaemon.Sample.Tests/CodeReviewDaemon.Sample.Tests.csproj|CodeReviewDaemon.Sample.Tests.Scenarios.DaemonReviewStageExecutorTests.Reviewed_keeps_one_loop_alive_across_collect_barrier_and_synthesis()",
    "dotnet|tests/CodeReviewDaemon.Sample.Tests/CodeReviewDaemon.Sample.Tests.csproj|CodeReviewDaemon.Sample.Tests.Scenarios.DaemonReviewStageExecutorTests.Reviewed_keeps_the_original_absolute_deadline_across_a_restart()",
    "dotnet|tests/CodeReviewDaemon.Sample.Tests/CodeReviewDaemon.Sample.Tests.csproj|CodeReviewDaemon.Sample.Tests.Scenarios.DaemonReviewStageExecutorTests.Reviewed_leaves_the_input_unchanged_when_the_store_has_no_knowledge_base()",
    "dotnet|tests/CodeReviewDaemon.Sample.Tests/CodeReviewDaemon.Sample.Tests.csproj|CodeReviewDaemon.Sample.Tests.Scenarios.DaemonReviewStageExecutorTests.Reviewed_names_the_feedback_record_by_the_path_the_agent_can_open()",
    "dotnet|tests/CodeReviewDaemon.Sample.Tests/CodeReviewDaemon.Sample.Tests.csproj|CodeReviewDaemon.Sample.Tests.Scenarios.DaemonReviewStageExecutorTests.Reviewed_opens_the_agents_brief_with_the_linked_work_item_chain()",
    "dotnet|tests/CodeReviewDaemon.Sample.Tests/CodeReviewDaemon.Sample.Tests.csproj|CodeReviewDaemon.Sample.Tests.Scenarios.DaemonReviewStageExecutorTests.Reviewed_persists_Empty_when_the_existing_comment_fetch_succeeds_with_nothing()",
    "dotnet|tests/CodeReviewDaemon.Sample.Tests/CodeReviewDaemon.Sample.Tests.csproj|CodeReviewDaemon.Sample.Tests.Scenarios.DaemonReviewStageExecutorTests.Reviewed_persists_Failed_when_the_existing_comment_listing_throws()",
    "dotnet|tests/CodeReviewDaemon.Sample.Tests/CodeReviewDaemon.Sample.Tests.csproj|CodeReviewDaemon.Sample.Tests.Scenarios.DaemonReviewStageExecutorTests.Reviewed_persists_NoPublisher_when_no_publisher_matches_the_run_provider()",
    "dotnet|tests/CodeReviewDaemon.Sample.Tests/CodeReviewDaemon.Sample.Tests.csproj|CodeReviewDaemon.Sample.Tests.Scenarios.DaemonReviewStageExecutorTests.Reviewed_persists_Ok_when_the_existing_comment_fetch_returns_at_least_one_comment()",
    "dotnet|tests/CodeReviewDaemon.Sample.Tests/CodeReviewDaemon.Sample.Tests.csproj|CodeReviewDaemon.Sample.Tests.Scenarios.DaemonReviewStageExecutorTests.Reviewed_persists_a_review_artifact_and_skips_optional_arms_by_default()",
    "dotnet|tests/CodeReviewDaemon.Sample.Tests/CodeReviewDaemon.Sample.Tests.csproj|CodeReviewDaemon.Sample.Tests.Scenarios.DaemonReviewStageExecutorTests.Reviewed_persists_no_authoritative_review_when_the_synthesis_turn_fails()",
    "dotnet|tests/CodeReviewDaemon.Sample.Tests/CodeReviewDaemon.Sample.Tests.csproj|CodeReviewDaemon.Sample.Tests.Scenarios.DaemonReviewStageExecutorTests.Reviewed_persists_the_provisional_and_the_authoritative_answers_as_separate_artifacts()",
    "dotnet|tests/CodeReviewDaemon.Sample.Tests/CodeReviewDaemon.Sample.Tests.csproj|CodeReviewDaemon.Sample.Tests.Scenarios.DaemonReviewStageExecutorTests.Reviewed_polls_an_already_accepted_synthesis_input_instead_of_queueing_a_second_one()",
    "dotnet|tests/CodeReviewDaemon.Sample.Tests/CodeReviewDaemon.Sample.Tests.csproj|CodeReviewDaemon.Sample.Tests.Scenarios.DaemonReviewStageExecutorTests.Reviewed_prepends_a_ranked_knowledge_digest_with_absolute_paths_when_the_store_has_an_index()",
    "dotnet|tests/CodeReviewDaemon.Sample.Tests/CodeReviewDaemon.Sample.Tests.csproj|CodeReviewDaemon.Sample.Tests.Scenarios.DaemonReviewStageExecutorTests.Reviewed_prepends_the_knowledge_base_toc_when_the_store_has_one()",
    "dotnet|tests/CodeReviewDaemon.Sample.Tests/CodeReviewDaemon.Sample.Tests.csproj|CodeReviewDaemon.Sample.Tests.Scenarios.DaemonReviewStageExecutorTests.Reviewed_prepends_the_pr_authors_own_feedback_record(string)",
    "dotnet|tests/CodeReviewDaemon.Sample.Tests/CodeReviewDaemon.Sample.Tests.csproj|CodeReviewDaemon.Sample.Tests.Scenarios.DaemonReviewStageExecutorTests.Reviewed_ranks_knowledge_against_files_the_bounded_diff_truncated_away()",
    "dotnet|tests/CodeReviewDaemon.Sample.Tests/CodeReviewDaemon.Sample.Tests.csproj|CodeReviewDaemon.Sample.Tests.Scenarios.DaemonReviewStageExecutorTests.Reviewed_ranks_knowledge_on_the_pr_title_when_no_changed_path_names_the_pattern()",
    "dotnet|tests/CodeReviewDaemon.Sample.Tests/CodeReviewDaemon.Sample.Tests.csproj|CodeReviewDaemon.Sample.Tests.Scenarios.DaemonReviewStageExecutorTests.Reviewed_re_drives_an_unfinished_provisional_turn_on_the_conversation_it_already_minted()",
    "dotnet|tests/CodeReviewDaemon.Sample.Tests/CodeReviewDaemon.Sample.Tests.csproj|CodeReviewDaemon.Sample.Tests.Scenarios.DaemonReviewStageExecutorTests.Reviewed_refuses_a_hosted_review_whose_loop_cannot_checkpoint_its_turns()",
    "dotnet|tests/CodeReviewDaemon.Sample.Tests/CodeReviewDaemon.Sample.Tests.csproj|CodeReviewDaemon.Sample.Tests.Scenarios.DaemonReviewStageExecutorTests.Reviewed_refuses_a_knowledge_entry_whose_path_escapes_the_knowledge_base()",
    "dotnet|tests/CodeReviewDaemon.Sample.Tests/CodeReviewDaemon.Sample.Tests.csproj|CodeReviewDaemon.Sample.Tests.Scenarios.DaemonReviewStageExecutorTests.Reviewed_restarts_an_interrupted_in_process_review_collect_only_and_never_promotes_the_provisional()",
    "dotnet|tests/CodeReviewDaemon.Sample.Tests/CodeReviewDaemon.Sample.Tests.csproj|CodeReviewDaemon.Sample.Tests.Scenarios.DaemonReviewStageExecutorTests.Reviewed_resumes_the_persisted_checkpoint_across_a_same_head_context_ready_replay()",
    "dotnet|tests/CodeReviewDaemon.Sample.Tests/CodeReviewDaemon.Sample.Tests.csproj|CodeReviewDaemon.Sample.Tests.Scenarios.DaemonReviewStageExecutorTests.Reviewed_resumes_the_persisted_hosted_conversation_instead_of_re_running_the_provisional_turn()",
    "dotnet|tests/CodeReviewDaemon.Sample.Tests/CodeReviewDaemon.Sample.Tests.csproj|CodeReviewDaemon.Sample.Tests.Scenarios.DaemonReviewStageExecutorTests.Reviewed_s2s_path_uses_the_configured_tool_assisted_effort()",
    "dotnet|tests/CodeReviewDaemon.Sample.Tests/CodeReviewDaemon.Sample.Tests.csproj|CodeReviewDaemon.Sample.Tests.Scenarios.DaemonReviewStageExecutorTests.Reviewed_sends_the_changed_paths_not_the_patch_or_the_tracked_file_manifest()",
    "dotnet|tests/CodeReviewDaemon.Sample.Tests/CodeReviewDaemon.Sample.Tests.csproj|CodeReviewDaemon.Sample.Tests.Scenarios.DaemonReviewStageExecutorTests.Reviewed_sends_todays_brief_unchanged_when_no_work_item_reader_is_wired()",
    "dotnet|tests/CodeReviewDaemon.Sample.Tests/CodeReviewDaemon.Sample.Tests.csproj|CodeReviewDaemon.Sample.Tests.Scenarios.DaemonReviewStageExecutorTests.Reviewed_starts_a_fresh_lifecycle_when_the_context_stage_was_re_entered_after_the_checkpoint()",
    "dotnet|tests/CodeReviewDaemon.Sample.Tests/CodeReviewDaemon.Sample.Tests.csproj|CodeReviewDaemon.Sample.Tests.Scenarios.DaemonReviewStageExecutorTests.Reviewed_surfaces_an_unreadable_checkpoint_instead_of_starting_a_second_review_on_top_of_it()",
    "dotnet|tests/CodeReviewDaemon.Sample.Tests/CodeReviewDaemon.Sample.Tests.csproj|CodeReviewDaemon.Sample.Tests.Scenarios.DaemonReviewStageExecutorTests.Reviewed_tells_the_reviewer_to_hand_the_feedback_record_to_its_sub_agents()",
    "dotnet|tests/CodeReviewDaemon.Sample.Tests/CodeReviewDaemon.Sample.Tests.csproj|CodeReviewDaemon.Sample.Tests.Scenarios.DaemonReviewStageExecutorTests.Reviewed_truncates_an_oversized_feedback_record_and_marks_it()",
    "dotnet|tests/CodeReviewDaemon.Sample.Tests/CodeReviewDaemon.Sample.Tests.csproj|CodeReviewDaemon.Sample.Tests.Scenarios.DaemonReviewStageExecutorTests.Reviewed_warns_about_an_oversized_index_even_with_no_toc_to_fall_back_on()",
    "dotnet|tests/CodeReviewDaemon.Sample.Tests/CodeReviewDaemon.Sample.Tests.csproj|CodeReviewDaemon.Sample.Tests.Scenarios.DaemonReviewStageExecutorTests.Reviewed_warns_when_an_oversized_index_parses_to_nothing_at_all()",
    "dotnet|tests/CodeReviewDaemon.Sample.Tests/CodeReviewDaemon.Sample.Tests.csproj|CodeReviewDaemon.Sample.Tests.Scenarios.DaemonReviewStageExecutorTests.Reviewed_with_no_completion_source_still_refuses_to_synthesize_against_a_closed_pr()",
    "dotnet|tests/CodeReviewDaemon.Sample.Tests/CodeReviewDaemon.Sample.Tests.csproj|CodeReviewDaemon.Sample.Tests.Scenarios.GitHubReviewCommentPublisherTests.ListExisting_stops_at_the_page_cap_and_drops_the_oldest_conversation()",
    "dotnet|tests/CodeReviewDaemon.Sample.Tests/CodeReviewDaemon.Sample.Tests.csproj|CodeReviewDaemon.Sample.Tests.Scenarios.JudgeAgentTests.JudgeAsync_persists_only_a_judge_artifact_with_score_rationale_and_variant()",
    "dotnet|tests/CodeReviewDaemon.Sample.Tests/CodeReviewDaemon.Sample.Tests.csproj|CodeReviewDaemon.Sample.Tests.Scenarios.JudgeAgentTests.JudgeAsync_records_a_malformed_verdict_instead_of_throwing()",
    "dotnet|tests/CodeReviewDaemon.Sample.Tests/CodeReviewDaemon.Sample.Tests.csproj|CodeReviewDaemon.Sample.Tests.Scenarios.JudgeAgentTests.JudgeAsync_records_the_variant_id_verbatim()",
    "dotnet|tests/CodeReviewDaemon.Sample.Tests/CodeReviewDaemon.Sample.Tests.csproj|CodeReviewDaemon.Sample.Tests.Scenarios.JudgeAgentTests.JudgeAsync_unwraps_a_fenced_json_verdict()",
    "dotnet|tests/CodeReviewDaemon.Sample.Tests/CodeReviewDaemon.Sample.Tests.csproj|CodeReviewDaemon.Sample.Tests.Scenarios.JudgeHarnessAdapterTests.A_malformed_reply_persists_no_score_at_all_and_names_the_abstention()",
    "dotnet|tests/CodeReviewDaemon.Sample.Tests/CodeReviewDaemon.Sample.Tests.csproj|CodeReviewDaemon.Sample.Tests.Scenarios.JudgeHarnessAdapterTests.A_parsed_reply_excluded_on_confidence_warns_and_persists_no_score()",
    "dotnet|tests/CodeReviewDaemon.Sample.Tests/CodeReviewDaemon.Sample.Tests.csproj|CodeReviewDaemon.Sample.Tests.Scenarios.JudgeHarnessAdapterTests.A_readable_reply_does_not_warn()",
    "dotnet|tests/CodeReviewDaemon.Sample.Tests/CodeReviewDaemon.Sample.Tests.csproj|CodeReviewDaemon.Sample.Tests.Scenarios.JudgeHarnessAdapterTests.A_zero_the_judge_actually_gave_is_persisted_as_a_zero()",
    "dotnet|tests/CodeReviewDaemon.Sample.Tests/CodeReviewDaemon.Sample.Tests.csproj|CodeReviewDaemon.Sample.Tests.Scenarios.JudgeHarnessAdapterTests.The_artifact_records_who_graded_it_and_whether_that_was_the_generator(string,bool)",
    "dotnet|tests/CodeReviewDaemon.Sample.Tests/CodeReviewDaemon.Sample.Tests.csproj|CodeReviewDaemon.Sample.Tests.Scenarios.JudgeHarnessAdapterTests.The_judge_profile_serves_v1_while_the_anchored_v2_prompt_ships_dark()",
    "dotnet|tests/CodeReviewDaemon.Sample.Tests/CodeReviewDaemon.Sample.Tests.csproj|CodeReviewDaemon.Sample.Tests.Scenarios.JudgeHarnessAdapterTests.The_v2_prompt_renders_every_anchor_of_the_rubric_it_scores()",
    "dotnet|tests/CodeReviewDaemon.Sample.Tests/CodeReviewDaemon.Sample.Tests.csproj|CodeReviewDaemon.Sample.Tests.Scenarios.PrOrchestratorTests.A_crashed_run_resumes_from_the_first_incomplete_stage()",
    "dotnet|tests/CodeReviewDaemon.Sample.Tests/CodeReviewDaemon.Sample.Tests.csproj|CodeReviewDaemon.Sample.Tests.Scenarios.PrOrchestratorTests.A_failure_marks_retry_pending_and_rethrows()",
    "dotnet|tests/CodeReviewDaemon.Sample.Tests/CodeReviewDaemon.Sample.Tests.csproj|CodeReviewDaemon.Sample.Tests.Scenarios.PrOrchestratorTests.A_fresh_run_executes_every_stage_in_order_and_completes()",
    "dotnet|tests/CodeReviewDaemon.Sample.Tests/CodeReviewDaemon.Sample.Tests.csproj|CodeReviewDaemon.Sample.Tests.Scenarios.PrOrchestratorTests.A_pr_no_longer_open_short_circuits_to_completed_without_executing_stages()",
    "dotnet|tests/CodeReviewDaemon.Sample.Tests/CodeReviewDaemon.Sample.Tests.csproj|CodeReviewDaemon.Sample.Tests.Scenarios.PrOrchestratorTests.Delivery_outcome_reports_no_findings_without_claiming_a_post()",
    "dotnet|tests/CodeReviewDaemon.Sample.Tests/CodeReviewDaemon.Sample.Tests.csproj|CodeReviewDaemon.Sample.Tests.Scenarios.PrOrchestratorTests.Delivery_outcome_requires_terminal_comment_outbox_evidence_to_claim_posted()",
    "dotnet|tests/CodeReviewDaemon.Sample.Tests/CodeReviewDaemon.Sample.Tests.csproj|CodeReviewDaemon.Sample.Tests.Scenarios.PrOrchestratorTests.Running_the_same_seed_twice_is_idempotent_and_does_no_work_the_second_time()",
    "dotnet|tests/CodeReviewDaemon.Sample.Tests/CodeReviewDaemon.Sample.Tests.csproj|CodeReviewDaemon.Sample.Tests.Scenarios.ReviewAgentTests.A_turn_is_not_started_once_the_shared_deadline_has_passed()",
    "dotnet|tests/CodeReviewDaemon.Sample.Tests/CodeReviewDaemon.Sample.Tests.csproj|CodeReviewDaemon.Sample.Tests.Scenarios.ReviewAgentTests.Both_turns_receive_the_one_supplied_absolute_deadline()",
    "dotnet|tests/CodeReviewDaemon.Sample.Tests/CodeReviewDaemon.Sample.Tests.csproj|CodeReviewDaemon.Sample.Tests.Scenarios.ReviewAgentTests.CollectProvisionalAsync_collects_the_finalized_assistant_text_and_run_id()",
    "dotnet|tests/CodeReviewDaemon.Sample.Tests/CodeReviewDaemon.Sample.Tests.csproj|CodeReviewDaemon.Sample.Tests.Scenarios.ReviewAgentTests.CollectProvisionalAsync_fails_when_the_agent_stream_was_severed_mid_answer()",
    "dotnet|tests/CodeReviewDaemon.Sample.Tests/CodeReviewDaemon.Sample.Tests.csproj|CodeReviewDaemon.Sample.Tests.Scenarios.ReviewAgentTests.CollectProvisionalAsync_ignores_streaming_deltas_and_thinking_text()",
    "dotnet|tests/CodeReviewDaemon.Sample.Tests/CodeReviewDaemon.Sample.Tests.csproj|CodeReviewDaemon.Sample.Tests.Scenarios.ReviewAgentTests.CollectProvisionalAsync_joins_multiple_assistant_messages_with_newlines()",
    "dotnet|tests/CodeReviewDaemon.Sample.Tests/CodeReviewDaemon.Sample.Tests.csproj|CodeReviewDaemon.Sample.Tests.Scenarios.ReviewAgentTests.CollectProvisionalAsync_keeps_only_the_final_generation_dropping_inter_turn_narration()",
    "dotnet|tests/CodeReviewDaemon.Sample.Tests/CodeReviewDaemon.Sample.Tests.csproj|CodeReviewDaemon.Sample.Tests.Scenarios.ReviewAgentTests.CollectProvisionalAsync_rejects_blank_input(string?)",
    "dotnet|tests/CodeReviewDaemon.Sample.Tests/CodeReviewDaemon.Sample.Tests.csproj|CodeReviewDaemon.Sample.Tests.Scenarios.ReviewAgentTests.CollectProvisionalAsync_returns_empty_text_when_the_agent_yields_no_assistant_prose()",
    "dotnet|tests/CodeReviewDaemon.Sample.Tests/CodeReviewDaemon.Sample.Tests.csproj|CodeReviewDaemon.Sample.Tests.Scenarios.ReviewAgentTests.CollectProvisionalAsync_sends_the_input_as_a_single_user_turn()",
    "dotnet|tests/CodeReviewDaemon.Sample.Tests/CodeReviewDaemon.Sample.Tests.csproj|CodeReviewDaemon.Sample.Tests.Scenarios.ReviewAgentTests.SynthesizeFinalAsync_propagates_a_generation_failure()",
    "dotnet|tests/CodeReviewDaemon.Sample.Tests/CodeReviewDaemon.Sample.Tests.csproj|CodeReviewDaemon.Sample.Tests.Scenarios.ReviewAgentTests.SynthesizeFinalAsync_runs_on_the_same_agent_and_returns_the_second_answer()",
    "dotnet|tests/CodeReviewDaemon.Sample.Tests/CodeReviewDaemon.Sample.Tests.csproj|CodeReviewDaemon.Sample.Tests.Scenarios.ReviewAgentTests.SynthesizeFinalAsync_suppresses_spawning_only_for_its_own_turn()",
    "dotnet|tests/CodeReviewDaemon.Sample.Tests/CodeReviewDaemon.Sample.Tests.csproj|CodeReviewDaemon.Sample.Tests.Scenarios.ReviewAgentTests.SynthesizeFinalAsync_throws_when_the_synthesis_answer_is_blank()",
    "dotnet|tests/CodeReviewDaemon.Sample.Tests/CodeReviewDaemon.Sample.Tests.csproj|CodeReviewDaemon.Sample.Tests.Scenarios.S2SReviewWorkspacePreparerTests.AdoptSlotAsync_names_the_leased_slot_as_the_workspace_and_runs_no_git()",
    "dotnet|tests/CodeReviewDaemon.Sample.Tests/CodeReviewDaemon.Sample.Tests.csproj|CodeReviewDaemon.Sample.Tests.Scenarios.S2SReviewWorkspacePreparerTests.AdoptSlotAsync_rejects_a_slot_dir_that_would_be_renamed_by_the_sanitizer()",
    "dotnet|tests/CodeReviewDaemon.Sample.Tests/CodeReviewDaemon.Sample.Tests.csproj|CodeReviewDaemon.Sample.Tests.Scenarios.S2SReviewWorkspacePreparerTests.AdoptSlotAsync_reuses_the_existing_workspace_for_a_recycled_slot()",
    "dotnet|tests/CodeReviewDaemon.Sample.Tests/CodeReviewDaemon.Sample.Tests.csproj|CodeReviewDaemon.Sample.Tests.Scenarios.S2SReviewWorkspacePreparerTests.DeriveLeaf_gives_repos_that_share_a_pr_number_different_leaves()",
    "dotnet|tests/CodeReviewDaemon.Sample.Tests/CodeReviewDaemon.Sample.Tests.csproj|CodeReviewDaemon.Sample.Tests.Scenarios.S2SReviewWorkspacePreparerTests.DeriveLeaf_produces_a_sanitize_stable_single_segment_leaf(string,string)",
    "dotnet|tests/CodeReviewDaemon.Sample.Tests/CodeReviewDaemon.Sample.Tests.csproj|CodeReviewDaemon.Sample.Tests.Scenarios.S2SReviewWorkspacePreparerTests.PrepareAsync_builds_the_ado_dev_azure_remote_from_org_project_and_repo()",
    "dotnet|tests/CodeReviewDaemon.Sample.Tests/CodeReviewDaemon.Sample.Tests.csproj|CodeReviewDaemon.Sample.Tests.Scenarios.S2SReviewWorkspacePreparerTests.PrepareAsync_host_clones_the_pr_base_and_head_into_the_leaf_dir_for_github()",
    "dotnet|tests/CodeReviewDaemon.Sample.Tests/CodeReviewDaemon.Sample.Tests.csproj|CodeReviewDaemon.Sample.Tests.Scenarios.S2SReviewWorkspacePreparerTests.PrepareAsync_preserves_a_failed_probe_for_an_existing_nonempty_checkout()",
    "dotnet|tests/CodeReviewDaemon.Sample.Tests/CodeReviewDaemon.Sample.Tests.csproj|CodeReviewDaemon.Sample.Tests.Scenarios.S2SReviewWorkspacePreparerTests.PrepareAsync_reuses_an_existing_workspace_for_the_same_leaf_without_creating_a_duplicate()",
    "dotnet|tests/CodeReviewDaemon.Sample.Tests/CodeReviewDaemon.Sample.Tests.csproj|CodeReviewDaemon.Sample.Tests.Scenarios.S2SReviewWorkspacePreparerTests.PrepareAsync_url_encodes_each_ado_remote_segment_so_a_spaced_org_still_clones()",
    "dotnet|tests/CodeReviewDaemon.Sample.Tests/CodeReviewDaemon.Sample.Tests.csproj|CodeReviewDaemon.Sample.Tests.Scenarios.StageMachineTests.Next_stage_advances_one_step()",
    "dotnet|tests/CodeReviewDaemon.Sample.Tests/CodeReviewDaemon.Sample.Tests.csproj|CodeReviewDaemon.Sample.Tests.Scenarios.StageMachineTests.Next_stage_after_terminal_is_null()",
    "dotnet|tests/CodeReviewDaemon.Sample.Tests/CodeReviewDaemon.Sample.Tests.csproj|CodeReviewDaemon.Sample.Tests.Scenarios.StageMachineTests.Order_is_the_fixed_linear_pipeline()",
    "dotnet|tests/CodeReviewDaemon.Sample.Tests/CodeReviewDaemon.Sample.Tests.csproj|CodeReviewDaemon.Sample.Tests.Scenarios.StageMachineTests.Remaining_stages_are_everything_strictly_after_the_last_completed()",
    "dotnet|tests/CodeReviewDaemon.Sample.Tests/CodeReviewDaemon.Sample.Tests.csproj|CodeReviewDaemon.Sample.Tests.Scenarios.StageMachineTests.Remaining_stages_at_terminal_is_empty()",
    "dotnet|tests/CodeReviewDaemon.Sample.Tests/CodeReviewDaemon.Sample.Tests.csproj|CodeReviewDaemon.Sample.Tests.Scenarios.StageMachineTests.Terminal_is_the_last_stage()",
    "dotnet|tests/CodeReviewDaemon.Sample.Tests/CodeReviewDaemon.Sample.Tests.csproj|CodeReviewDaemon.Sample.Tests.Scenarios.VariantReviewerTests.ReviewAsync_never_writes_to_the_reviewbot_filesystem()",
    "dotnet|tests/CodeReviewDaemon.Sample.Tests/CodeReviewDaemon.Sample.Tests.csproj|CodeReviewDaemon.Sample.Tests.Scenarios.VariantReviewerTests.ReviewAsync_persists_b_variant_output_to_sqlite_with_model_and_variant()",
    "dotnet|tests/CodeReviewDaemon.Sample.Tests/CodeReviewDaemon.Sample.Tests.csproj|CodeReviewDaemon.Sample.Tests.Scenarios.VariantReviewerTests.ReviewAsync_rejects_a_writing_variant()",
    "dotnet|tests/CodeReviewDaemon.Sample.Tests/CodeReviewDaemon.Sample.Tests.csproj|CodeReviewDaemon.Sample.Tests.Workspace.ReviewSlotPoolTests.Ctor_WithABlankSlotPrefix_ThrowsArgumentException()",
    "dotnet|tests/CodeReviewDaemon.Sample.Tests/CodeReviewDaemon.Sample.Tests.csproj|CodeReviewDaemon.Sample.Tests.Workspace.ReviewSlotPoolTests.Ctor_WithZeroMaxSlots_ThrowsArgumentOutOfRangeException()",
    "dotnet|tests/CodeReviewDaemon.Sample.Tests/CodeReviewDaemon.Sample.Tests.csproj|CodeReviewDaemon.Sample.Tests.Workspace.ReviewSlotPoolTests.LeaseAsync_AfterARefusal_HandsOutAFreshAddressInsteadOfTheRefusedOne()",
    "dotnet|tests/CodeReviewDaemon.Sample.Tests/CodeReviewDaemon.Sample.Tests.csproj|CodeReviewDaemon.Sample.Tests.Workspace.ReviewSlotPoolTests.LeaseAsync_AfterReturn_ReusesTheAddressWithoutInspectingStore()",
    "dotnet|tests/CodeReviewDaemon.Sample.Tests/CodeReviewDaemon.Sample.Tests.csproj|CodeReviewDaemon.Sample.Tests.Workspace.ReviewSlotPoolTests.LeaseAsync_FirstLease_AllocatesSlotAddressWithoutCreatingStore()",
    "dotnet|tests/CodeReviewDaemon.Sample.Tests/CodeReviewDaemon.Sample.Tests.csproj|CodeReviewDaemon.Sample.Tests.Workspace.ReviewSlotPoolTests.LeaseAsync_WhenALinkSitsBeneathTheRedirectedSlotDir_NamesTheSlotDirAndNotTheFarEnd()",
    "dotnet|tests/CodeReviewDaemon.Sample.Tests/CodeReviewDaemon.Sample.Tests.csproj|CodeReviewDaemon.Sample.Tests.Workspace.ReviewSlotPoolTests.LeaseAsync_WhenOnlyTheScratchDirIsRedirected_StillRefuses()",
    "dotnet|tests/CodeReviewDaemon.Sample.Tests/CodeReviewDaemon.Sample.Tests.csproj|CodeReviewDaemon.Sample.Tests.Workspace.ReviewSlotPoolTests.LeaseAsync_WhenOnlyTheStoreIsRedirected_StillRefuses()",
    "dotnet|tests/CodeReviewDaemon.Sample.Tests/CodeReviewDaemon.Sample.Tests.csproj|CodeReviewDaemon.Sample.Tests.Workspace.ReviewSlotPoolTests.LeaseAsync_WhenPoolExhausted_BlocksUntilSlotIsReturned()",
    "dotnet|tests/CodeReviewDaemon.Sample.Tests/CodeReviewDaemon.Sample.Tests.csproj|CodeReviewDaemon.Sample.Tests.Workspace.ReviewSlotPoolTests.LeaseAsync_WhenTheSlotDirIsRedirected_RefusesAndCreatesNothingThroughIt()",
    "dotnet|tests/CodeReviewDaemon.Sample.Tests/CodeReviewDaemon.Sample.Tests.csproj|CodeReviewDaemon.Sample.Tests.Workspace.ReviewSlotPoolTests.LeaseAsync_WithACustomSlotPrefix_NamesTheSlotDirWithIt()",
    "dotnet|tests/CodeReviewDaemon.Sample.Tests/CodeReviewDaemon.Sample.Tests.csproj|CodeReviewDaemon.Sample.Tests.Workspace.ReviewSlotPoolTests.RetireAsync_DoesNotHandTheRetiredAddressOutAgain()",
    "dotnet|tests/CodeReviewDaemon.Sample.Tests/CodeReviewDaemon.Sample.Tests.csproj|CodeReviewDaemon.Sample.Tests.Workspace.ReviewSlotPoolTests.RetireAsync_StillReleasesTheLease()",
    "dotnet|tests/CodeReviewDaemon.Sample.Tests/CodeReviewDaemon.Sample.Tests.csproj|CodeReviewDaemon.Sample.Tests.Workspace.ReviewSlotPoolTests.SlotDirectoryName_OnTheS2SPath_SurvivesLmStreamingsSanitizerUnchanged(int)",
    "dotnet|tests/CodeReviewDaemon.Sample.Tests/CodeReviewDaemon.Sample.Tests.csproj|CodeReviewDaemon.Sample.Tests.Workspace.ReviewSlotPreparerTests.EnsureStoreAsync_HostPreparer_ClonesWithNoWorkingDirectory()",
    "dotnet|tests/CodeReviewDaemon.Sample.Tests/CodeReviewDaemon.Sample.Tests.csproj|CodeReviewDaemon.Sample.Tests.Workspace.ReviewSlotPreparerTests.EnsureStoreAsync_HostPreparer_ReusesAnUnmarkedStore()",
    "dotnet|tests/CodeReviewDaemon.Sample.Tests/CodeReviewDaemon.Sample.Tests.csproj|CodeReviewDaemon.Sample.Tests.Workspace.ReviewSlotPreparerTests.EnsureStoreAsync_SandboxPreparer_ClonesFromTheContainerWorkspaceRoot()",
    "dotnet|tests/CodeReviewDaemon.Sample.Tests/CodeReviewDaemon.Sample.Tests.csproj|CodeReviewDaemon.Sample.Tests.Workspace.ReviewSlotPreparerTests.EnsureStoreAsync_SdkPreparer_ReclonesAnUnmarkedHostPreparedStoreAndWritesMarker()",
    "dotnet|tests/CodeReviewDaemon.Sample.Tests/CodeReviewDaemon.Sample.Tests.csproj|CodeReviewDaemon.Sample.Tests.Workspace.ReviewSlotPreparerTests.EnsureStoreAsync_SdkPreparer_ReusesAMarkedStore()",
    "dotnet|tests/CodeReviewDaemon.Sample.Tests/CodeReviewDaemon.Sample.Tests.csproj|CodeReviewDaemon.Sample.Tests.Workspace.ReviewSlotPreparerTests.EnsureStoreAsync_SdkPreparer_ReusesAStoreWhoseMarkerIsTooLargeToRead()",
    "dotnet|tests/CodeReviewDaemon.Sample.Tests/CodeReviewDaemon.Sample.Tests.csproj|CodeReviewDaemon.Sample.Tests.Workspace.ReviewSlotPreparerTests.PrepareAsync_ASigkilledMergeBaseIsIndeterminateNotUnrelatedHistories()",
    "dotnet|tests/CodeReviewDaemon.Sample.Tests/CodeReviewDaemon.Sample.Tests.csproj|CodeReviewDaemon.Sample.Tests.Workspace.ReviewSlotPreparerTests.PrepareAsync_ASigkilledReachableCountIsIndeterminateNotAnExhaustedHistory()",
    "dotnet|tests/CodeReviewDaemon.Sample.Tests/CodeReviewDaemon.Sample.Tests.csproj|CodeReviewDaemon.Sample.Tests.Workspace.ReviewSlotPreparerTests.PrepareAsync_ASigkilledShallowProbeIsIndeterminateNotAConfirmedFullClone()",
    "dotnet|tests/CodeReviewDaemon.Sample.Tests/CodeReviewDaemon.Sample.Tests.csproj|CodeReviewDaemon.Sample.Tests.Workspace.ReviewSlotPreparerTests.PrepareAsync_AWatchdogKilledMergeBaseIsIndeterminateNotUnrelatedHistories()",
    "dotnet|tests/CodeReviewDaemon.Sample.Tests/CodeReviewDaemon.Sample.Tests.csproj|CodeReviewDaemon.Sample.Tests.Workspace.ReviewSlotPreparerTests.PrepareAsync_AWatchdogKilledReachableCountIsIndeterminateNotAnExhaustedHistory()",
    "dotnet|tests/CodeReviewDaemon.Sample.Tests/CodeReviewDaemon.Sample.Tests.csproj|CodeReviewDaemon.Sample.Tests.Workspace.ReviewSlotPreparerTests.PrepareAsync_AWatchdogKilledShallowProbeIsIndeterminateNotAConfirmedFullClone()",
    "dotnet|tests/CodeReviewDaemon.Sample.Tests/CodeReviewDaemon.Sample.Tests.csproj|CodeReviewDaemon.Sample.Tests.Workspace.ReviewSlotPreparerTests.PrepareAsync_ClearsAStaleLockLeftInTheStoreByAPriorLease()",
    "dotnet|tests/CodeReviewDaemon.Sample.Tests/CodeReviewDaemon.Sample.Tests.csproj|CodeReviewDaemon.Sample.Tests.Workspace.ReviewSlotPreparerTests.PrepareAsync_CorruptStderrOnAGitStep_ThrowsSlotCorrupt()",
    "dotnet|tests/CodeReviewDaemon.Sample.Tests/CodeReviewDaemon.Sample.Tests.csproj|CodeReviewDaemon.Sample.Tests.Workspace.ReviewSlotPreparerTests.PrepareAsync_DeepensAShallowCheckoutAndResolvesOnceTheFetchBuysTheHistory()",
    "dotnet|tests/CodeReviewDaemon.Sample.Tests/CodeReviewDaemon.Sample.Tests.csproj|CodeReviewDaemon.Sample.Tests.Workspace.ReviewSlotPreparerTests.PrepareAsync_DoesNotDeepenWhenTheMergeBaseIsAlreadyReachable()",
    "dotnet|tests/CodeReviewDaemon.Sample.Tests/CodeReviewDaemon.Sample.Tests.csproj|CodeReviewDaemon.Sample.Tests.Workspace.ReviewSlotPreparerTests.PrepareAsync_DoesNotTouchLocalPacksWhenObjectStoreMaintenanceIsOff()",
    "dotnet|tests/CodeReviewDaemon.Sample.Tests/CodeReviewDaemon.Sample.Tests.csproj|CodeReviewDaemon.Sample.Tests.Workspace.ReviewSlotPreparerTests.PrepareAsync_ExistingOriginBranch_ReusesItInsteadOfTheDefaultBranch()",
    "dotnet|tests/CodeReviewDaemon.Sample.Tests/CodeReviewDaemon.Sample.Tests.csproj|CodeReviewDaemon.Sample.Tests.Workspace.ReviewSlotPreparerTests.PrepareAsync_GenuinelyAbsentNestedGitDirOnCheckout_StillTakesTheBenignCarveOut()",
    "dotnet|tests/CodeReviewDaemon.Sample.Tests/CodeReviewDaemon.Sample.Tests.csproj|CodeReviewDaemon.Sample.Tests.Workspace.ReviewSlotPreparerTests.PrepareAsync_HostPreparer_ClearsStaleStateWithoutPosixFind()",
    "dotnet|tests/CodeReviewDaemon.Sample.Tests/CodeReviewDaemon.Sample.Tests.csproj|CodeReviewDaemon.Sample.Tests.Workspace.ReviewSlotPreparerTests.PrepareAsync_HostPreparer_RefusesAScratchRootThatIsItselfRedirected()",
    "dotnet|tests/CodeReviewDaemon.Sample.Tests/CodeReviewDaemon.Sample.Tests.csproj|CodeReviewDaemon.Sample.Tests.Workspace.ReviewSlotPreparerTests.PrepareAsync_HostPreparer_StoreCleanupUnreadable_RaisesTheRefusalTypeNotReclone()",
    "dotnet|tests/CodeReviewDaemon.Sample.Tests/CodeReviewDaemon.Sample.Tests.csproj|CodeReviewDaemon.Sample.Tests.Workspace.ReviewSlotPreparerTests.PrepareAsync_HostPreparer_WipesScratchWithHostFilesystemApis()",
    "dotnet|tests/CodeReviewDaemon.Sample.Tests/CodeReviewDaemon.Sample.Tests.csproj|CodeReviewDaemon.Sample.Tests.Workspace.ReviewSlotPreparerTests.PrepareAsync_MergeBaseExitOneIsAnAnswerAndStillEarnsTheUnrelatedClaim()",
    "dotnet|tests/CodeReviewDaemon.Sample.Tests/CodeReviewDaemon.Sample.Tests.csproj|CodeReviewDaemon.Sample.Tests.Workspace.ReviewSlotPreparerTests.PrepareAsync_NewBranch_BranchesFromDefaultBranchAndAdvancesSubmodule()",
    "dotnet|tests/CodeReviewDaemon.Sample.Tests/CodeReviewDaemon.Sample.Tests.csproj|CodeReviewDaemon.Sample.Tests.Workspace.ReviewSlotPreparerTests.PrepareAsync_NonCorruptHygieneRestoreFailure_DoesNotReclone()",
    "dotnet|tests/CodeReviewDaemon.Sample.Tests/CodeReviewDaemon.Sample.Tests.csproj|CodeReviewDaemon.Sample.Tests.Workspace.ReviewSlotPreparerTests.PrepareAsync_PresentButCorruptNestedGitDirOnCheckout_ThrowsSlotCorrupt()",
    "dotnet|tests/CodeReviewDaemon.Sample.Tests/CodeReviewDaemon.Sample.Tests.csproj|CodeReviewDaemon.Sample.Tests.Workspace.ReviewSlotPreparerTests.PrepareAsync_RepacksKeepingUnreachableBetweenTheDeepeningFetchAndTheReAsk()",
    "dotnet|tests/CodeReviewDaemon.Sample.Tests/CodeReviewDaemon.Sample.Tests.csproj|CodeReviewDaemon.Sample.Tests.Workspace.ReviewSlotPreparerTests.PrepareAsync_ReturnsThePosixJoinedPreparedCheckoutPaths()",
    "dotnet|tests/CodeReviewDaemon.Sample.Tests/CodeReviewDaemon.Sample.Tests.csproj|CodeReviewDaemon.Sample.Tests.Workspace.ReviewSlotPreparerTests.PrepareAsync_ReviewedSubmoduleFailsToInit_ThrowsSlotCorrupt()",
    "dotnet|tests/CodeReviewDaemon.Sample.Tests/CodeReviewDaemon.Sample.Tests.csproj|CodeReviewDaemon.Sample.Tests.Workspace.ReviewSlotPreparerTests.PrepareAsync_ReviewedSubmoduleTransientInitFailure_DoesNotDriveReclone()",
    "dotnet|tests/CodeReviewDaemon.Sample.Tests/CodeReviewDaemon.Sample.Tests.csproj|CodeReviewDaemon.Sample.Tests.Workspace.ReviewSlotPreparerTests.PrepareAsync_ReviewedSubmoduleUnknownInitFailure_DoesNotDriveReclone()",
    "dotnet|tests/CodeReviewDaemon.Sample.Tests/CodeReviewDaemon.Sample.Tests.csproj|CodeReviewDaemon.Sample.Tests.Workspace.ReviewSlotPreparerTests.PrepareAsync_SaysSomethingDifferentWhenTheCountWasKilledThanWhenTheHistoryIsExhausted()",
    "dotnet|tests/CodeReviewDaemon.Sample.Tests/CodeReviewDaemon.Sample.Tests.csproj|CodeReviewDaemon.Sample.Tests.Workspace.ReviewSlotPreparerTests.PrepareAsync_StoreWithoutGitDir_ThrowsSlotNeedsReclone()",
    "dotnet|tests/CodeReviewDaemon.Sample.Tests/CodeReviewDaemon.Sample.Tests.csproj|CodeReviewDaemon.Sample.Tests.Workspace.ReviewSlotPreparerTests.PrepareAsync_ThreadsTheMergeBaseCommitIdWhenAlreadyReachable()",
    "dotnet|tests/CodeReviewDaemon.Sample.Tests/CodeReviewDaemon.Sample.Tests.csproj|CodeReviewDaemon.Sample.Tests.Workspace.ReviewSlotPreparerTests.PrepareAsync_TransientStderrOnAGitStep_ThrowsInvalidOperation_NotCorrupt()",
    "dotnet|tests/CodeReviewDaemon.Sample.Tests/CodeReviewDaemon.Sample.Tests.csproj|CodeReviewDaemon.Sample.Tests.Workspace.ReviewSlotPreparerTests.PrepareAsync_UnansweredHygieneProbe_ThrowsItsOwnType_NotRecloneOrRetire()",
    "dotnet|tests/CodeReviewDaemon.Sample.Tests/CodeReviewDaemon.Sample.Tests.csproj|CodeReviewDaemon.Sample.Tests.Workspace.ReviewSlotPreparerTests.PrepareAsync_WipesTheScratchDirectory()",
    "dotnet|tests/CodeReviewDaemon.Sample.Tests/CodeReviewDaemon.Sample.Tests.csproj|CodeReviewDaemon.Sample.Tests.Workspace.ReviewSlotPreparerTests.RecloneStoreAsync_HostPreparer_DeletesTheStoreWithHostFilesystemApis()",
    "dotnet|tests/CodeReviewDaemon.Sample.Tests/CodeReviewDaemon.Sample.Tests.csproj|CodeReviewDaemon.Sample.Tests.Workspace.ReviewSlotPreparerTests.RecloneStoreAsync_HostPreparer_DoesNotReachThroughALinkOutOfTheStore()",
    "dotnet|tests/CodeReviewDaemon.Sample.Tests/CodeReviewDaemon.Sample.Tests.csproj|CodeReviewDaemon.Sample.Tests.Workspace.ReviewSlotPreparerTests.RecloneStoreAsync_HostPreparer_RefusesADirectoryInsideTheStoreItCannotList()",
    "dotnet|tests/CodeReviewDaemon.Sample.Tests/CodeReviewDaemon.Sample.Tests.csproj|CodeReviewDaemon.Sample.Tests.Workspace.ReviewSlotPreparerTests.RecloneStoreAsync_HostPreparer_RefusesARedirectedEntryItIsNotPermittedToUnlink()",
    "dotnet|tests/CodeReviewDaemon.Sample.Tests/CodeReviewDaemon.Sample.Tests.csproj|CodeReviewDaemon.Sample.Tests.Workspace.ReviewSlotPreparerTests.RecloneStoreAsync_HostPreparer_RefusesAStoreRootItCannotInspect()",
    "dotnet|tests/CodeReviewDaemon.Sample.Tests/CodeReviewDaemon.Sample.Tests.csproj|CodeReviewDaemon.Sample.Tests.Workspace.ReviewSlotPreparerTests.RecloneStoreAsync_HostPreparer_RefusesAStoreRootThatIsAFileSymlink()",
    "dotnet|tests/CodeReviewDaemon.Sample.Tests/CodeReviewDaemon.Sample.Tests.csproj|CodeReviewDaemon.Sample.Tests.Workspace.ReviewSlotPreparerTests.RecloneStoreAsync_HostPreparer_RefusesAStoreRootThatIsItselfRedirected()",
    "dotnet|tests/CodeReviewDaemon.Sample.Tests/CodeReviewDaemon.Sample.Tests.csproj|CodeReviewDaemon.Sample.Tests.Workspace.ReviewSlotPreparerTests.SdkOwnershipMarker_LivesUnderGitMetadataSoHygieneCleanCannotDeleteIt()"
)

function Assert-MeasuredCorpus {
    param([object[]]$Declarations, [object[]]$ManifestRows, [int]$BaselineCount = 9393, [string[]]$ReviewedRetiredIds = $reviewedRetiredMeasuredIds)
    $inventoryIds = [System.Collections.Generic.HashSet[string]]::new([StringComparer]::Ordinal)
    foreach ($declaration in $Declarations) { [void]$inventoryIds.Add($declaration.id) }
    $expectedMeasured = $BaselineCount
    foreach ($id in $ReviewedRetiredIds) {
        if (-not $inventoryIds.Contains($id)) { $expectedMeasured--; continue }
        $retained = @($ManifestRows | Where-Object id -eq $id)
        Assert-True ($retained.Count -eq 1 -and $retained[0].coverageEvidence -eq "measured") "Still-inventoried retired identity $id must retain its measured classification."
    }
    Assert-Count @($ManifestRows | Where-Object coverageEvidence -eq "measured").Count $expectedMeasured "Measured coverage classifications"
    Assert-True (
        @($ManifestRows | Where-Object coverageEvidence -in @("no-coverage-capture", "not-in-capture")).Count -eq
        $Declarations.Count - $expectedMeasured
    ) "Every declaration outside the frozen measured corpus must retain an explicit unmeasured coverage classification."
    return $expectedMeasured
}

function Test-MeasuredCorpusRetirements {
    $rows = @(
        @{ id = "active-one"; coverageEvidence = "measured" },
        @{ id = "active-two"; coverageEvidence = "measured" },
        @{ id = "replacement"; coverageEvidence = "not-in-capture" }
    )
    $declarations = @($rows | ForEach-Object { @{ id = $_.id } })
    $count = Assert-MeasuredCorpus -Declarations $declarations -ManifestRows $rows -BaselineCount 3 -ReviewedRetiredIds @("reviewed-retired")
    Assert-True ($count -eq 2) "Only a reviewed identity absent from the inventory may leave the frozen corpus."
    $presentRows = $rows + @{ id = "reviewed-retired"; coverageEvidence = "measured" }
    $presentDeclarations = $declarations + @{ id = "reviewed-retired" }
    $count = Assert-MeasuredCorpus -Declarations $presentDeclarations -ManifestRows $presentRows -BaselineCount 3 -ReviewedRetiredIds @("reviewed-retired")
    Assert-True ($count -eq 3) "A reviewed retirement must not reduce the corpus while that identity is still inventoried."
    # A compensating measured row keeps the aggregate count green, so only the identity check catches this downgrade.
    $downgradedRows = @(
        @{ id = "active-one"; coverageEvidence = "measured" },
        @{ id = "active-two"; coverageEvidence = "measured" },
        @{ id = "replacement"; coverageEvidence = "measured" },
        @{ id = "reviewed-retired"; coverageEvidence = "not-in-capture" }
    )
    $rejected = $false
    try { Assert-MeasuredCorpus -Declarations $presentDeclarations -ManifestRows $downgradedRows -BaselineCount 3 -ReviewedRetiredIds @("reviewed-retired") | Out-Null }
    catch { $rejected = $_.Exception.Message -like "*must retain its measured classification*" }
    Assert-True $rejected "A still-present reviewed identity cannot be downgraded even if another row compensates for its count."
    $rejected = $false
    try { Assert-MeasuredCorpus -Declarations @($declarations | Where-Object id -ne "active-one") -ManifestRows @($rows | Where-Object id -ne "active-one") -BaselineCount 3 -ReviewedRetiredIds @("reviewed-retired") | Out-Null }
    catch { $rejected = $_.Exception.Message -like "Measured coverage classifications*" }
    Assert-True $rejected "An unreviewed deletion must not silently reduce the frozen corpus."
}

Test-MeasuredCorpusRetirements
if ($MeasuredCorpusOnly) { Write-Host "PASS: measured-corpus retirements require reviewed identities absent from inventory."; return }
$fixture = Join-Path ([System.IO.Path]::GetTempPath()) "priority-tests-$([guid]::NewGuid().ToString('N'))"
function Invoke-FixtureGit {
    param([string[]]$Arguments)
    $routing = @("GIT_DIR", "GIT_WORK_TREE", "GIT_INDEX_FILE", "GIT_COMMON_DIR")
    $previous = @{}
    foreach ($name in $routing) {
        $item = Get-Item -LiteralPath "Env:$name" -ErrorAction SilentlyContinue
        if ($null -ne $item) { $previous[$name] = $item.Value }
        Remove-Item -LiteralPath "Env:$name" -ErrorAction SilentlyContinue
    }
    try { & git -C $fixture @Arguments }
    finally {
        foreach ($name in $routing) { Remove-Item -LiteralPath "Env:$name" -ErrorAction SilentlyContinue }
        foreach ($name in $previous.Keys) { Set-Item -LiteralPath "Env:$name" -Value $previous[$name] }
    }
}
function Set-FixtureFile {
    param([string]$Path, [string]$Content)
    $full = Join-Path $fixture $Path
    New-Item -ItemType Directory -Path (Split-Path $full -Parent) -Force | Out-Null
    [System.IO.File]::WriteAllText($full, $Content)
}
function Get-Plan {
    param([hashtable]$Options = @{})
    & $runner -RepositoryRoot $fixture @Options | ConvertFrom-Json
}
function New-TrxDocument {
    param(
        [object[]]$Results,
        [object[]]$Definitions,
        [switch]$WithoutResults,
        [switch]$WithoutDefinitions
    )
    $resultXml = @(
        foreach ($result in $Results) {
            $id = if ($result.ContainsKey("Id")) { " testId=`"$($result.Id)`"" } else { "" }
            "<UnitTestResult$id testName=`"$([System.Security.SecurityElement]::Escape($result.Name))`" outcome=`"$($result.Outcome)`" />"
        }
    ) -join ""
    $definitionRows = if ($PSBoundParameters.ContainsKey("Definitions")) { $Definitions } else { $Results }
    $definitionXml = @(
        foreach ($result in $definitionRows) {
            if ($result.ContainsKey("Id") -and $result.ContainsKey("Class") -and $result.ContainsKey("Method")) {
                "<UnitTest id=`"$($result.Id)`"><TestMethod className=`"$($result.Class)`" name=`"$($result.Method)`" /></UnitTest>"
            }
        }
    ) -join ""
    $resultsNode = if ($WithoutResults) { "" } else { "<Results>$resultXml</Results>" }
    $definitionsNode = if ($WithoutDefinitions) { "" } else { "<TestDefinitions>$definitionXml</TestDefinitions>" }
    return "<?xml version=`"1.0`" encoding=`"UTF-8`"?><TestRun xmlns=`"http://microsoft.com/schemas/VisualStudio/TeamTest/2010`">$resultsNode$definitionsNode</TestRun>"
}
function Set-TrxPlans {
    param([object[]]$Plans)
    $global:PriorityTrxPlans = [System.Collections.Generic.List[object]]::new()
    foreach ($plan in $Plans) { $global:PriorityTrxPlans.Add($plan) }
    $global:PriorityTrxPlanIndex = 0
}
New-Item -ItemType Directory -Path $fixture | Out-Null
try {
    Invoke-FixtureGit -Arguments @("init", "--quiet")
    if ($LASTEXITCODE -ne 0) { throw "Fixture git init failed." }
    Set-FixtureFile "src/Core/Core.csproj" '<Project><PropertyGroup><TargetFramework>net9.0</TargetFramework></PropertyGroup></Project>'
    $solution = "Microsoft Visual Studio Solution File, Format Version 12.00`n"
    $solution += 'Project("{FAKE}") = "Core", "src/Core/Core.csproj", "{CORE}"' + "`nEndProject`n"
    $policy = @()
    foreach ($tier in 0..3) {
        $path = "tests/Tier$tier/Tier$tier.csproj"
        Set-FixtureFile $path '<Project><PropertyGroup><TargetFrameworks>net8.0;net9.0</TargetFrameworks><IsTestProject>true</IsTestProject></PropertyGroup><ItemGroup><ProjectReference Include="../../src/Core/Core.csproj" /></ItemGroup></Project>'
        Set-FixtureFile "tests/Tier$tier/Tests.cs" 'class Tests {}'
        $solution += "Project(`"{FAKE}`") = `"Tier$tier`", `"$path`", `"{T$tier}`"`nEndProject`n"
        $policy += @{ kind = "dotnet-project"; path = $path; priority = "P$tier"; rationale = "Fixture tier $tier"; requirements = @("not-audited") } | ConvertTo-Json -Compress
    }
    Set-FixtureFile "LmDotnetTools.sln" $solution
    Set-FixtureFile "scripts/test-priorities.ndjson" ($policy -join "`n")
    $all = Get-Plan
    Assert-True ($all.tests.Count -eq 4 -and $all.selectedCount -eq 4) "All priorities must retain every test suite."
    Assert-True ($all.unclassifiedProjects.Count -eq 1) "Unclassified project uncertainty must remain visible."
    Assert-True (@($all.tests | Where-Object runtimeStatus -ne "not-run").Count -eq 0) "Preview must never claim execution."
    foreach ($tier in 0..3) {
        $plan = Get-Plan @{ Priority = @("P$tier") }
        Assert-True ($plan.selectedCount -eq 1 -and ($plan.tests | Where-Object selected).priority -eq "P$tier") "Exact priority selection must work for P$tier."
    }
    Set-FixtureFile "tests/Tier2/Tier2.csproj" '<Project><Import Project="../../test-settings.props" /></Project>'
    $inherited = Get-Plan @{ Fast = $true; ChangedPath = @("tests/Tier3/Tests.cs") }
    Assert-True (-not ($inherited.tests | Where-Object path -eq "tests/Tier2/Tier2.csproj").selected) "Unrelated imported test metadata must not force dependency tests into a scoped run."
    $changedInherited = Get-Plan @{ Fast = $true; ChangedPath = @("tests/Tier2/Tests.cs") }
    Assert-True ($changedInherited.impact.mode -eq "selected" -and $changedInherited.selectedCount -eq 1 -and ($changedInherited.tests | Where-Object selected).path -eq "tests/Tier2/Tier2.csproj") "An actually changed imported test candidate must remain selected through known ownership, not full fallback."
    Set-FixtureFile "tests/Tier2/Tier2.csproj" '<Project><PropertyGroup><TargetFrameworks>net8.0;net9.0</TargetFrameworks><IsTestProject>true</IsTestProject></PropertyGroup><ItemGroup><ProjectReference Include="../../src/Core/Core.csproj" /></ItemGroup></Project>'
    $combined = Get-Plan @{ Priority = @("P0", "P2", "P2") }
    Assert-True ($combined.selectedCount -eq 2) "Repeated/multiple priorities must form a set."
    $fast = Get-Plan @{ Fast = $true; ChangedPath = @("tests/Tier3/Tests.cs") }
    Assert-True ($fast.selectedCount -eq 1 -and -not ($fast.tests | Where-Object priority -eq "P0").selected) "Scoped fast mode includes affected P3 but excludes unrelated global P0."
    $scopedTier = Get-Plan @{ Fast = $true; Priority = @("P1"); ChangedPath = @("tests/Tier3/Tests.cs") }
    Assert-True ($scopedTier.selectedCount -eq 1 -and ($scopedTier.tests | Where-Object selected).priority -eq "P3") "Directly edited tests survive an explicit priority subset."
    $coreTier = Get-Plan @{ Priority = @("P1"); ChangedPath = @("src/Core/Thing.cs") }
    Assert-True ($coreTier.selectedCount -eq 1 -and ($coreTier.tests | Where-Object selected).priority -eq "P1") "ChangedPath scope and priority selection must compose without Fast."
    $projectScope = Get-Plan @{ Project = @("tests/Tier3/Tier3.csproj"); Priority = @("P3") }
    $dotSegmentProjectScope = Get-Plan @{ Project = @("tests/Tier2/../Tier3/Tier3.csproj"); Priority = @("P3") }
    Assert-True (
        $dotSegmentProjectScope.selectedCount -eq $projectScope.selectedCount -and
        (($dotSegmentProjectScope.tests | Where-Object selected).path -join ",") -ceq
        (($projectScope.tests | Where-Object selected).path -join ",")
    ) "Equivalent dot-segment and canonical project scopes must produce the same selected project set."
    $escapedProjectScope = $false
    try { Get-Plan @{ Project = @("../outside.csproj") } | Out-Null }
    catch { $escapedProjectScope = $_.Exception.Message -like '*escapes the repository root*' }
    Assert-True $escapedProjectScope "A project scope escaping the repository root must be rejected."
    Assert-True ($projectScope.selectedCount -eq 1 -and ($projectScope.tests | Where-Object selected).priority -eq "P3") "Explicit project scope must exclude unrelated P0 and dependency projects."
    $projectWrongTier = Get-Plan @{ Project = @("tests/Tier3/Tier3.csproj"); Priority = @("P1") }
    Assert-True ($projectWrongTier.selectedCount -eq 0) "An explicit project is a scope, not a directly edited test override."
    Assert-True (@($fast.tests | Where-Object { $_.selected -and $_.priority -eq "P3" }).Count -eq 1) "Affected lower-cadence suites must not vanish."
    Assert-True (($fast.tests | Where-Object selected).selectionReason -eq "directly-changed-tests") "Declaration planning must preserve the specific direct-change reason."
    $closure = Get-Plan @{ Fast = $true; ChangedPath = @("src/Core/Thing.cs") }
    Assert-True ($closure.selectedCount -eq 4 -and $closure.impact.mode -eq "selected" -and $closure.impact.reason -eq "project-closure") "Changed library selects every consumer priority through the graph, not full fallback."
    $unknownChange = Get-Plan @{ Fast = $true; ChangedPath = @("unknown.txt") }
    Assert-True ($unknownChange.selectedCount -eq 4 -and $unknownChange.impact.mode -eq "full" -and $unknownChange.impact.reason -eq "unowned-path") "Unknown impact must expand through the unowned-path fallback."
    Set-FixtureFile "tests/New/New.csproj" '<Project><PropertyGroup><IsTestProject>true</IsTestProject></PropertyGroup></Project>'
    $unknown = Get-Plan @{ Priority = @("P0") }
    Assert-True ($unknown.selectedCount -eq 2) "Unassigned new test suite must join any priority selection."
    $new = $unknown.tests | Where-Object path -eq "tests/New/New.csproj"
    Assert-True ($new.priority -eq "unassigned" -and $new.selected -and $new.requirements -contains "not-audited") "Unknown is selected, not implicitly safe."
    Set-FixtureFile "scripts/test-priorities.ndjson" (($policy + '{"kind":"dotnet-project","path":"tests/Deleted/Deleted.csproj","priority":"P2","rationale":"stale","requirements":["not-audited"]}') -join "`n")
    $stale = Get-Plan @{ Priority = @("P0") }
    Assert-True ($stale.policyStatus -eq "stale" -and $stale.selectedCount -eq 5) "Stale classification must expand, not narrow."
    Set-FixtureFile "scripts/test-priorities.ndjson" 'not json'
    $invalid = Get-Plan @{ Priority = @("P0") }
    Assert-True ($invalid.policyStatus -eq "invalid" -and $invalid.selectedCount -eq 5) "Invalid policy fails open for selection, closed for execution."
    Set-FixtureFile "scripts/test-priorities.ndjson" ($policy -join "`n")
    $invalidContainerRule = $policy[0] | ConvertFrom-Json
    $invalidContainerRule.PSObject.Properties.Remove("requirements")
    Set-FixtureFile "scripts/test-priorities.ndjson" ((@($invalidContainerRule | ConvertTo-Json -Compress) + @($policy | Select-Object -Skip 1)) -join "`n")
    Assert-True ((Get-Plan).policyStatus -eq "invalid") "A container rule must explicitly carry requirements."
    $invalidContainerRule = $policy[0] | ConvertFrom-Json
    $invalidContainerRule.requirements = "not-audited"
    Set-FixtureFile "scripts/test-priorities.ndjson" ((@($invalidContainerRule | ConvertTo-Json -Compress) + @($policy | Select-Object -Skip 1)) -join "`n")
    Assert-True ((Get-Plan).policyStatus -eq "invalid") "Container requirements must be a nonempty string array, not a scalar."
    Set-FixtureFile "scripts/test-priorities.ndjson" ($policy -join "`n")
    $global:PriorityTestInvocations = [System.Collections.Generic.List[object]]::new()
    function global:dotnet { $global:PriorityTestInvocations.Add(@($args)); $global:LASTEXITCODE = 0 }
    $blocked = $false
    try { & $runner -RepositoryRoot $fixture -Priority P1 -Execute | Out-Null } catch { $blocked = $_.Exception.Message -like '*authorization*' }
    Assert-True ($blocked -and $global:PriorityTestInvocations.Count -eq 0) "Preflight must block entire run before any unapproved command executes."
    $policy += @{ kind = "dotnet-project"; path = "tests/New/New.csproj"; priority = "P2"; rationale = "New fixture"; requirements = @("not-audited") } | ConvertTo-Json -Compress
    Set-FixtureFile "scripts/test-priorities.ndjson" ($policy -join "`n")
    & $runner -RepositoryRoot $fixture -Priority P0 -Execute -ApprovedPath "tests/Tier0/Tier0.csproj" | Out-Null
    Assert-True ($global:PriorityTestInvocations.Count -eq 1) "Approved selected project must execute once, not once per framework or duplicate tier."
    $arguments = $global:PriorityTestInvocations[0]
    Assert-True ($arguments[0] -eq "test" -and $arguments -contains "--no-build" -and $arguments -contains "--no-restore" -and $arguments -notcontains "--filter") "Execution must preserve all theory rows and TFMs without implicit restore/build."
    function global:dotnet { $global:LASTEXITCODE = 23 }
    $failed = $false
    try { & $runner -RepositoryRoot $fixture -Priority P0 -Execute -ApprovedPath "tests/Tier0/Tier0.csproj" | Out-Null } catch { $failed = $_.Exception.Message -like '*23*' }
    Assert-True $failed "Native test failure must propagate."
    $global:LASTEXITCODE = 0
    $cases = @(
        @{ kind = "vitest-file"; path = "samples/LmStreaming.Sample/ClientApp/src/example.test.ts"; priority = "P1"; rationale = "Client fixture"; requirements = @("not-audited") },
        @{ kind = "powershell-test"; path = "scripts/example.Tests.ps1"; priority = "P1"; rationale = "Script fixture"; requirements = @("not-audited") },
        @{ kind = "python-test"; path = "tests/test_example.py"; priority = "P1"; rationale = "Python fixture"; requirements = @("not-audited") },
        @{ kind = "manual-browser-script"; path = "samples/LmStreaming.Sample/playwright-scripts/example.mjs"; priority = "P3"; rationale = "Manual fixture"; requirements = @("manual-scenario") }
    )
    foreach ($case in $cases) {
        Set-FixtureFile $case.path 'DO NOT EXECUTE: fixture payload'
        $policy += $case | ConvertTo-Json -Compress
    }
    $atomicRules = @(& (Join-Path $PSScriptRoot "Get-TestInventory.ps1") -RepositoryRoot $fixture -IncludeDeclarations | ForEach-Object { $_ | ConvertFrom-Json } | Where-Object kind -eq "test-declaration" | ForEach-Object {
        $containerRule = @($cases | Where-Object path -eq $_.path)[0]
        @{ kind = "test-declaration"; id = $_.id; path = $_.path; sourceHash = $_.sourceHash; priority = $containerRule.priority; rationale = "Fixture atomic script contract"; evidence = @("$($_.sourcePath):1"); reviewState = "reviewed"; requirements = @("not-audited"); component = "fixture scripts"; uncertainties = @(); coverageEvidence = "not-in-capture" } | ConvertTo-Json -Compress
    })
    $policy += $atomicRules
    Set-FixtureFile "scripts/test-priorities.ndjson" ($policy -join "`n")
    $all = Get-Plan
    Assert-True ($all.tests.Count -eq 9 -and $all.selectedCount -eq 9) "All includes .NET and every non-.NET surface."
    $fast = Get-Plan @{ Fast = $true; ChangedPath = @("tests/Tier3/Tests.cs") }
    Assert-True (@($fast.tests | Where-Object { $_.kind -ne "dotnet-project" -and $_.selected }).Count -eq 0) "Unrelated client and scripts must not join an isolated test-project change."
    $clientChange = Get-Plan @{ Fast = $true; ChangedPath = @("samples/LmStreaming.Sample/ClientApp/src/example.test.ts") }
    Assert-True (($clientChange.tests | Where-Object kind -eq "vitest-file").selected -and @($clientChange.tests | Where-Object { $_.kind -eq "dotnet-project" -and $_.selected }).Count -eq 0) "Known client component scope cannot fall back into unrelated core projects."
    $global:PriorityTestInvocations.Clear()
    function global:dotnet { $global:PriorityTestInvocations.Add(@("dotnet") + @($args)); $global:LASTEXITCODE = 0 }
    function global:pwsh { $global:PriorityTestInvocations.Add(@("pwsh") + @($args)); $global:LASTEXITCODE = 0 }
    function global:python { $global:PriorityTestInvocations.Add(@("python") + @($args)); $global:LASTEXITCODE = 0 }
    function global:npm { $global:PriorityTestInvocations.Add(@("npm") + @($args)); $global:LASTEXITCODE = 0 }
    $paths = @(($all.tests | Where-Object priority -eq "P1").path)
    & $runner -RepositoryRoot $fixture -Priority P1 -Execute -ApprovedPath $paths | Out-Null
    Assert-True ($global:PriorityTestInvocations.Count -eq 4) "Approved mixed P1 executes one command per selected surface."
    $pythonArgs = @($global:PriorityTestInvocations | Where-Object { $_[0] -eq "python" })[0]
    Assert-True ($pythonArgs -contains "pytest") "Python must use pytest rather than execute module imports directly."
    $npmArgs = @($global:PriorityTestInvocations | Where-Object { $_[0] -eq "npm" })[0]
    # PowerShell consumes -- when binding a function mock; native invocation retains it.
    foreach ($arg in @("--prefix", "exec", "--no", "vitest", "run", "--root", "src/example.test.ts")) {
        Assert-True ($npmArgs -contains $arg) "Vitest dispatch must contain $arg to use local dependencies and run without watching."
    }
    $pwshArgs = @($global:PriorityTestInvocations | Where-Object { $_[0] -eq "pwsh" })[0]
    Assert-True ($pwshArgs -contains "-NoProfile" -and $pwshArgs -contains "-File") "PowerShell dispatch must be a profile-free file invocation."
    # Kind narrows which surfaces a run covers when another modality's dependencies are not
    # provisioned. It must exclude the other modality outright, not merely reorder it.
    $dotnetOnly = Get-Plan @{ Priority = @("P1"); Kind = @("dotnet-project") }
    Assert-True (
        @($dotnetOnly.tests | Where-Object { $_.selected -and $_.kind -ne "dotnet-project" }).Count -eq 0 -and
        @($dotnetOnly.tests | Where-Object { $_.selected -and $_.kind -eq "dotnet-project" }).Count -gt 0
    ) "Kind must restrict the selection to the requested surface kinds while keeping them."
    Assert-True (
        @($all.tests | Where-Object { $_.selected -and $_.kind -eq "vitest-file" }).Count -gt 0
    ) "The unfiltered fixture must still select a client surface, or the Kind assertion proves nothing."
    $global:PriorityTestInvocations.Clear()
    & $runner -RepositoryRoot $fixture -Priority P1 -Kind dotnet-project -Execute -ApproveSelectedProjects | Out-Null
    Assert-True (
        @($global:PriorityTestInvocations | Where-Object { $_[0] -ceq "npm" }).Count -eq 0 -and
        @($global:PriorityTestInvocations | Where-Object { $_[0] -ceq "dotnet" }).Count -gt 0
    ) "A kind-restricted run must never dispatch an excluded modality's command."
    $global:PriorityTestInvocations.Clear()
    $blocked = $false
    try { & $runner -RepositoryRoot $fixture -Priority P3 -Execute -ApprovedPath @(($all.tests | Where-Object priority -eq "P3").path) | Out-Null } catch { $blocked = $_.Exception.Message -like '*manual scenario*' }
    Assert-True ($blocked -and $global:PriorityTestInvocations.Count -eq 0) "Manual scenario blocks all selected commands before execution."
    $repositoryPlan = & $runner -RepositoryRoot (Join-Path $PSScriptRoot "..") | ConvertFrom-Json
    Assert-True ($repositoryPlan.policyStatus -eq "present") "Checked-in priority manifest must match the actual inventory.$([Environment]::NewLine)$(Format-PolicyDrift $repositoryPlan)"
    Assert-True (@($repositoryPlan.tests | Where-Object priority -eq "unassigned").Count -eq 0) "Every current test surface must have an explicit or kind-default assignment."
    Assert-True (@($repositoryPlan.tests | Where-Object priority -eq "P0").Count -gt 0) "Component baseline assignments must not become empty."
    # The inventory is authoritative. Shared literal totals lose increments when independent PRs
    # add tests; the runner must instead reject every missing, duplicate or stale reviewed identity.
    Assert-True ($repositoryPlan.declarationSummary.known -gt 0) "The repository declaration inventory must not be empty."
    Assert-True ($repositoryPlan.declarationSummary.reviewed -eq $repositoryPlan.declarationSummary.known) "Every inventoried declaration must have exactly one current reviewed policy row."
    foreach ($repositoryTier in @("P0", "P1")) {
        $tierPlan = & $runner -RepositoryRoot (Join-Path $PSScriptRoot "..") -Priority $repositoryTier | ConvertFrom-Json
        $unsupportedTierSubsets = @(
            $tierPlan.tests |
            Where-Object {
                $_.selected -and
                $_.kind -eq "dotnet-project" -and
                $_.declarations.Count -gt 0 -and
                @($_.declarations | Where-Object selected).Count -lt $_.declarations.Count -and
                $_.filter.mode -ne "subset"
            }
        )
        Assert-True ($unsupportedTierSubsets.Count -eq 0) "The current $repositoryTier selection must not contain a dotnet subset that execution preflight rejects."
    }
    $repositoryDeclarations = @($repositoryPlan.tests | ForEach-Object { @($_.declarations) })
    Assert-True ($repositoryDeclarations.Count -eq $repositoryPlan.declarationSummary.known) "The plan must retain every inventoried declaration."
    Assert-True (@($repositoryDeclarations | Where-Object priority -notin @("P0", "P1", "P2", "P3")).Count -eq 0) "Every declaration must retain a valid priority."
    Assert-True (@($repositoryDeclarations | Where-Object reviewState -ne "reviewed").Count -eq 0) "The checked-in declaration policy cannot contain unreviewed families."
    $manifestRows = @([System.IO.File]::ReadAllLines((Join-Path $PSScriptRoot "test-priorities.ndjson")) | Where-Object { -not [string]::IsNullOrWhiteSpace($_) } | ForEach-Object { $_ | ConvertFrom-Json })
    Assert-True (@($manifestRows | Where-Object kind -eq "test-declaration").Count -eq $repositoryPlan.declarationSummary.known) "Manifest declaration rows must exactly cover the current inventory."
    Assert-True (@($manifestRows | Where-Object kind -ne "test-declaration").Count -eq 41) "Manifest integration must preserve all 41 container/default rows, including the offline backup Python tests."
    Assert-True (@($manifestRows | Where-Object { $_.kind -eq "test-declaration" -and $_.p1FloorExemption -eq "vacuous" }).Count -eq 5) "Manifest integration must preserve the five reviewed vacuity exemptions."
    # Measured rows only ever leave this corpus when the declaration itself is deleted upstream;
    # nothing in this tooling may downgrade a measured row to an unmeasured one.
    Assert-MeasuredCorpus -Declarations $repositoryDeclarations -ManifestRows @($manifestRows | Where-Object kind -eq "test-declaration") | Out-Null
    Assert-True (@($manifestRows | Where-Object { $_.kind -eq "test-declaration" -and $_.path -like "samples/LmStreaming.Sample/ClientApp/*" }).Count -eq 0) "Client tests remain whole-suite and must not acquire declaration rows in this phase."
    foreach ($changed in @("samples/LmStreaming.Sample/Program.cs", "src/LmStreaming.AspNetCore/SelectionProbe.cs")) {
        $scopedPlan = & $runner -RepositoryRoot (Join-Path $PSScriptRoot "..") -Fast -ChangedPath $changed | ConvertFrom-Json
        Assert-True ($scopedPlan.impact.mode -eq "selected" -and $scopedPlan.impact.reason -eq "project-closure") "High-level source changes must use consumer closure, not a full fallback."
        Assert-True (@($scopedPlan.tests | Where-Object { $_.selected -and $_.path -like "tests/LmCore.Tests/*" }).Count -eq 0) "High-level changes must exclude unrelated LmCore tests."
        Assert-True (@($scopedPlan.tests | Where-Object { $_.selected -and $_.path -like "tests/LmStreaming.Sample.Tests/*" }).Count -eq 1) "High-level changes must still include the Sample test consumer."
    }
    Set-FixtureFile "tests/Tier0/Tests.cs" 'namespace Cases; public class Tests { [Xunit.Fact] public void Critical() {} [Xunit.Theory, Xunit.InlineData(1), Xunit.InlineData(2)] public void Regression(int value) {} }'
    $sourceRows = @(& (Join-Path $PSScriptRoot "Get-TestInventory.ps1") -RepositoryRoot $fixture -IncludeDeclarations | ForEach-Object { $_ | ConvertFrom-Json })
    $caseRules = @($sourceRows | Where-Object { $_.kind -eq "test-declaration" -and $_.path -eq "tests/Tier0/Tier0.csproj" } | ForEach-Object {
        @{ kind = "test-declaration"; id = $_.id; path = $_.path; sourceHash = $_.sourceHash; priority = $(if ($_.method -eq "Critical") { "P0" } else { "P2" }); rationale = "Fixture assertion contract"; evidence = @("tests/Tier0/Tests.cs:1"); reviewState = "reviewed"; requirements = @("not-audited"); component = "fixture tier zero"; uncertainties = @(); coverageEvidence = "not-in-capture" } | ConvertTo-Json -Compress
    })
    Set-FixtureFile "scripts/test-priorities.ndjson" (($policy + $caseRules) -join "`n")
    $casePlan = Get-Plan @{ Project = @("tests/Tier0/Tier0.csproj"); Priority = @("P0") }
    Assert-True ($casePlan.policyStatus -eq "present") "Declaration policies must coexist with container records in the existing manifest."
    Assert-True (
        @($casePlan.tests | Where-Object { $_.requirements -isnot [array] }).Count -eq 0
    ) "Every surface requirements field must remain a JSON array."
    Assert-True (
        @($casePlan.tests | ForEach-Object { @($_.declarations) } | ForEach-Object { $_ } | Where-Object { $_.requirements -isnot [array] -or $_.declarationGaps -isnot [array] -or $_.skipConditions -isnot [array] }).Count -eq 0
    ) "Every declaration requirements, declarationGaps and skipConditions field must remain a JSON array."
    Assert-True (
        @($casePlan.tests | Where-Object { $_.declarationGaps -isnot [array] }).Count -eq 0
    ) "Every surface declarationGaps field must remain a JSON array."
    $invalidCaseRule = $caseRules[0] | ConvertFrom-Json
    $invalidCaseRule.component = ""
    Set-FixtureFile "scripts/test-priorities.ndjson" (($policy + @($invalidCaseRule | ConvertTo-Json -Compress) + @($caseRules | Select-Object -Skip 1)) -join "`n")
    Assert-True ((Get-Plan).policyStatus -eq "invalid") "A declaration rule without a component must make the policy invalid."
    $invalidCaseRule = $caseRules[0] | ConvertFrom-Json
    $invalidCaseRule.PSObject.Properties.Remove("sourceHash")
    Set-FixtureFile "scripts/test-priorities.ndjson" (($policy + @($invalidCaseRule | ConvertTo-Json -Compress) + @($caseRules | Select-Object -Skip 1)) -join "`n")
    Assert-True ((Get-Plan).policyStatus -eq "invalid") "A declaration rule must explicitly carry sourceHash, including null for atomic scripts."
    foreach ($field in @("evidence", "requirements")) {
        $invalidCaseRule = $caseRules[0] | ConvertFrom-Json
        $invalidCaseRule.$field = "not-an-array"
        Set-FixtureFile "scripts/test-priorities.ndjson" (($policy + @($invalidCaseRule | ConvertTo-Json -Compress) + @($caseRules | Select-Object -Skip 1)) -join "`n")
        Assert-True ((Get-Plan).policyStatus -eq "invalid") "Declaration $field must be an array, not a scalar string."
    }
    $invalidCaseRule = $caseRules[0] | ConvertFrom-Json
    $invalidCaseRule.requirements = @("offline")
    Set-FixtureFile "scripts/test-priorities.ndjson" (($policy + @($invalidCaseRule | ConvertTo-Json -Compress) + @($caseRules | Select-Object -Skip 1)) -join "`n")
    Assert-True ((Get-Plan).policyStatus -eq "invalid") "Declaration requirements must retain not-audited."
    $invalidCaseRule = $caseRules[0] | ConvertFrom-Json
    $invalidCaseRule.uncertainties = "not-an-array"
    Set-FixtureFile "scripts/test-priorities.ndjson" (($policy + @($invalidCaseRule | ConvertTo-Json -Compress) + @($caseRules | Select-Object -Skip 1)) -join "`n")
    Assert-True ((Get-Plan).policyStatus -eq "invalid") "Declaration uncertainties must be an array."
    $invalidCaseRule = $caseRules[0] | ConvertFrom-Json
    $invalidCaseRule | Add-Member -NotePropertyName p1FloorExemption -NotePropertyValue "unsupported"
    Set-FixtureFile "scripts/test-priorities.ndjson" (($policy + @($invalidCaseRule | ConvertTo-Json -Compress) + @($caseRules | Select-Object -Skip 1)) -join "`n")
    Assert-True ((Get-Plan).policyStatus -eq "invalid") "Only the reviewed vacuous floor exemption is valid."
    $invalidCaseRule = $caseRules[0] | ConvertFrom-Json
    $invalidCaseRule.coverageEvidence = "unknown"
    Set-FixtureFile "scripts/test-priorities.ndjson" (($policy + @($invalidCaseRule | ConvertTo-Json -Compress) + @($caseRules | Select-Object -Skip 1)) -join "`n")
    Assert-True ((Get-Plan).policyStatus -eq "invalid") "Coverage evidence must use the durable three-state vocabulary."
    $invalidCaseRule = $caseRules[0] | ConvertFrom-Json
    $invalidCaseRule | Add-Member -NotePropertyName coverageBasis -NotePropertyValue ([pscustomobject]@{ greedyRank = 1; marginalNewSpans = 2; exclusiveSpans = 1; addsNothingNew = $false; inP0Prefix = $true })
    Set-FixtureFile "scripts/test-priorities.ndjson" (($policy + @($invalidCaseRule | ConvertTo-Json -Compress) + @($caseRules | Select-Object -Skip 1)) -join "`n")
    Assert-True ((Get-Plan).policyStatus -eq "invalid") "An unmeasured declaration must not carry a coverage basis."
    $invalidCaseRule = $caseRules[0] | ConvertFrom-Json
    $invalidCaseRule.coverageEvidence = "measured"
    Set-FixtureFile "scripts/test-priorities.ndjson" (($policy + @($invalidCaseRule | ConvertTo-Json -Compress) + @($caseRules | Select-Object -Skip 1)) -join "`n")
    Assert-True ((Get-Plan).policyStatus -eq "invalid") "Measured coverage evidence must carry its compact basis."
    $invalidCaseRule | Add-Member -NotePropertyName coverageBasis -NotePropertyValue ([pscustomobject]@{ greedyRank = $null; marginalNewSpans = -1; exclusiveSpans = 0; addsNothingNew = $true; inP0Prefix = $false })
    Set-FixtureFile "scripts/test-priorities.ndjson" (($policy + @($invalidCaseRule | ConvertTo-Json -Compress) + @($caseRules | Select-Object -Skip 1)) -join "`n")
    Assert-True ((Get-Plan).policyStatus -eq "invalid") "Measured coverage counts must be nonnegative integers."
    $invalidCaseRule.coverageBasis.marginalNewSpans = 0
    $invalidCaseRule.coverageBasis.addsNothingNew = "true"
    Set-FixtureFile "scripts/test-priorities.ndjson" (($policy + @($invalidCaseRule | ConvertTo-Json -Compress) + @($caseRules | Select-Object -Skip 1)) -join "`n")
    Assert-True ((Get-Plan).policyStatus -eq "invalid") "Measured coverage flags must be booleans."
    $invalidCaseRule.coverageBasis.addsNothingNew = $true
    Set-FixtureFile "scripts/test-priorities.ndjson" (($policy + @($invalidCaseRule | ConvertTo-Json -Compress) + @($caseRules | Select-Object -Skip 1)) -join "`n")
    Assert-True ((Get-Plan).policyStatus -eq "present") "A complete typed measured coverage basis must remain valid."
    Set-FixtureFile "scripts/test-priorities.ndjson" (($policy + $caseRules) -join "`n")
    Assert-True ($casePlan.declarationSummary.known -ge 2 -and $casePlan.declarationSummary.reviewed -eq $casePlan.declarationSummary.known) "Report complete declaration coverage separately from container counts."
    $tier0 = $casePlan.tests | Where-Object path -eq "tests/Tier0/Tier0.csproj"
    Assert-True ($tier0.declarations.Count -eq 2 -and @($tier0.declarations | Where-Object selected).Count -eq 1) "Priority selection must distinguish individual methods in the same project."
    Assert-True (($tier0.declarations | Where-Object selected).method -eq "Critical") "P0 must not select an explicitly P2 theory family."
    Assert-True (($tier0.declarations | Where-Object method -eq "Regression").staticRowCount -eq 2) "Unselected theory rows remain accounted for."
    $changedProject = Get-Plan @{ ChangedPath = @("tests/Tier0/Tier0.csproj"); Priority = @("P2") }
    $changedProjectTier0 = $changedProject.tests | Where-Object path -eq "tests/Tier0/Tier0.csproj"
    Assert-True (
        @($changedProjectTier0.declarations | Where-Object selected).Count -eq
        $changedProjectTier0.declarations.Count
    ) "A directly changed test project file must retain every owned family regardless of an explicit priority subset."
    $missingRulePolicy = @($policy + @($caseRules | Select-Object -First 1))
    Set-FixtureFile "scripts/test-priorities.ndjson" ($missingRulePolicy -join "`n")
    $missingRule = Get-Plan @{ Project = @("tests/Tier0/Tier0.csproj"); Priority = @("P0") }
    Assert-True ($missingRule.policyStatus -eq "stale" -and @($missingRule.policyErrors | Where-Object { $_ -like "Missing declaration priority rule:*" }).Count -eq 1) "One missing declaration rule must make the policy stale instead of silently selecting an unassigned family."
    Set-FixtureFile "scripts/test-priorities.ndjson" ($policy -join "`n")
    $missingAllRules = Get-Plan @{ Project = @("tests/Tier0/Tier0.csproj"); Priority = @("P0") }
    Assert-True ($missingAllRules.policyStatus -eq "stale" -and @($missingAllRules.policyErrors | Where-Object { $_ -like "Missing declaration priority rule:*" }).Count -eq 2) "Removing every declaration rule must not silently restore whole-container policy."
    Set-FixtureFile "scripts/test-priorities.ndjson" (($policy + $caseRules) -join "`n")
    Set-FixtureFile "tests/Tier0/Tests.cs" 'namespace Cases; public class Tests { [Xunit.Fact] public void Critical() {} [Xunit.Fact] public void Critical(int value) {} [Xunit.Theory, Xunit.InlineData(1), Xunit.InlineData(2)] public void Regression(int value) {} }'
    $overloadRows = @(& (Join-Path $PSScriptRoot "Get-TestInventory.ps1") -RepositoryRoot $fixture -IncludeDeclarations | ForEach-Object { $_ | ConvertFrom-Json })
    $overloadRules = @($overloadRows | Where-Object { $_.kind -eq "test-declaration" -and $_.path -eq "tests/Tier0/Tier0.csproj" } | ForEach-Object {
        @{ kind = "test-declaration"; id = $_.id; path = $_.path; sourceHash = $_.sourceHash; priority = $(if ($_.method -eq "Regression") { "P0" } else { "P2" }); rationale = "Fixture overload contract"; evidence = @("tests/Tier0/Tests.cs:1"); reviewState = "reviewed"; requirements = @("not-audited"); component = "fixture overload"; uncertainties = @(); coverageEvidence = "not-in-capture" } | ConvertTo-Json -Compress
    })
    Set-FixtureFile "scripts/test-priorities.ndjson" (($policy + $overloadRules) -join "`n")
    $overloadPlan = Get-Plan @{ Project = @("tests/Tier0/Tier0.csproj"); Priority = @("P0") }
    $overloadTier0 = $overloadPlan.tests | Where-Object path -eq "tests/Tier0/Tier0.csproj"
    Assert-True (@($overloadTier0.declarations | Where-Object method -eq "Critical").Count -eq 2) "Stable declaration IDs must retain both overloaded source methods."
    Assert-True ($overloadTier0.filter.mode -eq "subset" -and $overloadTier0.filter.expression -eq "FullyQualifiedName=Cases.Tests.Regression") "An overload pair wholly outside the selection must not block an otherwise unambiguous subset."
    $mixedOverloadRules = @($overloadRows | Where-Object { $_.kind -eq "test-declaration" -and $_.path -eq "tests/Tier0/Tier0.csproj" } | ForEach-Object {
        @{ kind = "test-declaration"; id = $_.id; path = $_.path; sourceHash = $_.sourceHash; priority = $(if ($_.method -eq "Critical" -and -not $_.signature) { "P0" } else { "P2" }); rationale = "Fixture overload contract"; evidence = @("tests/Tier0/Tests.cs:1"); reviewState = "reviewed"; requirements = @("not-audited"); component = "fixture overload"; uncertainties = @(); coverageEvidence = "not-in-capture" } | ConvertTo-Json -Compress
    })
    Set-FixtureFile "scripts/test-priorities.ndjson" (($policy + $mixedOverloadRules) -join "`n")
    $mixedOverloadPlan = Get-Plan @{ Project = @("tests/Tier0/Tier0.csproj"); Priority = @("P0") }
    $mixedOverloadTier0 = $mixedOverloadPlan.tests | Where-Object path -eq "tests/Tier0/Tier0.csproj"
    Assert-True ($mixedOverloadTier0.filter.mode -eq "unsupported-ambiguous-executable-identity" -and $null -eq $mixedOverloadTier0.filter.expression) "Selecting only one overload must fail closed instead of emitting a class-and-method filter that selects both."
    $global:PriorityTestInvocations.Clear()
    $overloadBlocked = $false
    try { & $runner -RepositoryRoot $fixture -Project "tests/Tier0/Tier0.csproj" -Priority P0 -Execute -ApprovedPath "tests/Tier0/Tier0.csproj" | Out-Null }
    catch { $overloadBlocked = $_.Exception.Message -like '*no usable declaration filter*' }
    Assert-True ($overloadBlocked -and $global:PriorityTestInvocations.Count -eq 0) "Unsupported overload filtering must block before any test command starts."
    Set-FixtureFile "tests/Tier0/Tests.cs" 'namespace Cases; public abstract class BaseTests { [Xunit.Fact] public void Critical() {} } public abstract class IntermediateTests : BaseTests {} public sealed class ConcreteTests : IntermediateTests {} public class OtherTests { [Xunit.Fact] public void Regression() {} }'
    $inheritedRows = @(& (Join-Path $PSScriptRoot "Get-TestInventory.ps1") -RepositoryRoot $fixture -IncludeDeclarations | ForEach-Object { $_ | ConvertFrom-Json })
    $inheritedRules = @($inheritedRows | Where-Object { $_.kind -eq "test-declaration" -and $_.path -eq "tests/Tier0/Tier0.csproj" } | ForEach-Object {
        @{ kind = "test-declaration"; id = $_.id; path = $_.path; sourceHash = $_.sourceHash; priority = $(if ($_.method -eq "Critical") { "P0" } else { "P2" }); rationale = "Fixture inherited contract"; evidence = @("tests/Tier0/Tests.cs:1"); reviewState = "reviewed"; requirements = @("not-audited"); component = "fixture inheritance"; uncertainties = @(); coverageEvidence = "not-in-capture" } | ConvertTo-Json -Compress
    })
    Set-FixtureFile "scripts/test-priorities.ndjson" (($policy + $inheritedRules) -join "`n")
    $inheritedPlan = Get-Plan @{ Project = @("tests/Tier0/Tier0.csproj"); Priority = @("P0") }
    $inheritedTier0 = $inheritedPlan.tests | Where-Object path -eq "tests/Tier0/Tier0.csproj"
    Assert-True (($inheritedTier0.declarations | Where-Object method -eq "Critical").declarationGaps -contains "abstract-declaring-type-requires-discovery") "An abstract-base source family must expose that its concrete executable identity needs discovery."
    Assert-True ($inheritedTier0.filter.mode -eq "unsupported-inherited-executable-identity" -and $null -eq $inheritedTier0.filter.expression) "An inherited family subset must not emit the abstract base FQN as an executable filter."
    $global:PriorityTestInvocations.Clear()
    $inheritedBlocked = $false
    try { & $runner -RepositoryRoot $fixture -Project "tests/Tier0/Tier0.csproj" -Priority P0 -Execute -ApprovedPath "tests/Tier0/Tier0.csproj" | Out-Null }
    catch { $inheritedBlocked = $_.Exception.Message -like '*no usable declaration filter*' }
    Assert-True ($inheritedBlocked -and $global:PriorityTestInvocations.Count -eq 0) "Inherited source identity uncertainty must block before any test command starts."
    Set-FixtureFile "tests/Tier0/Tests.cs" 'namespace Cases; public abstract class BaseTests { [Xunit.Fact] public void Critical() {} } public sealed class FirstTests : BaseTests {} public sealed class SecondTests : BaseTests {} public class OtherTests { [Xunit.Fact] public void Regression() {} }'
    $resolvedInheritedRows = @(& (Join-Path $PSScriptRoot "Get-TestInventory.ps1") -RepositoryRoot $fixture -IncludeDeclarations | ForEach-Object { $_ | ConvertFrom-Json })
    $resolvedInheritedRules = @($resolvedInheritedRows | Where-Object { $_.kind -eq "test-declaration" -and $_.path -eq "tests/Tier0/Tier0.csproj" } | ForEach-Object {
        @{ kind = "test-declaration"; id = $_.id; path = $_.path; sourceHash = $_.sourceHash; priority = $(if ($_.method -eq "Critical") { "P0" } else { "P2" }); rationale = "Fixture resolved inheritance contract"; evidence = @("tests/Tier0/Tests.cs:1"); reviewState = "reviewed"; requirements = @("not-audited"); component = "fixture resolved inheritance"; uncertainties = @(); coverageEvidence = "not-in-capture" } | ConvertTo-Json -Compress
    })
    Set-FixtureFile "scripts/test-priorities.ndjson" (($policy + $resolvedInheritedRules) -join "`n")
    $resolvedInheritedPlan = Get-Plan @{ Project = @("tests/Tier0/Tier0.csproj"); Priority = @("P0") }
    $resolvedInheritedTier0 = $resolvedInheritedPlan.tests | Where-Object path -eq "tests/Tier0/Tier0.csproj"
    Assert-True (
        $resolvedInheritedTier0.filter.mode -eq "subset" -and
        ($resolvedInheritedTier0.filter.clauses -join ",") -eq
        "FullyQualifiedName=Cases.FirstTests.Critical,FullyQualifiedName=Cases.SecondTests.Critical" -and
        $resolvedInheritedTier0.filter.expectedCount -eq 2
    ) "A statically proven concrete inheritance set must emit one exact filter clause per runtime family."
    Set-FixtureFile "tests/Tier0/Tests.cs" 'namespace Cases; public abstract partial class PartialBase {} public partial class PartialBase { [Xunit.Fact] public void Critical() {} } public sealed class Concrete : PartialBase {} public class OtherTests { [Xunit.Fact] public void Regression() {} }'
    $partialRows = @(& (Join-Path $PSScriptRoot "Get-TestInventory.ps1") -RepositoryRoot $fixture -IncludeDeclarations | ForEach-Object { $_ | ConvertFrom-Json })
    $partialRules = @($partialRows | Where-Object { $_.kind -eq "test-declaration" -and $_.path -eq "tests/Tier0/Tier0.csproj" } | ForEach-Object {
        @{ kind = "test-declaration"; id = $_.id; path = $_.path; sourceHash = $_.sourceHash; priority = $(if ($_.method -eq "Critical") { "P0" } else { "P2" }); rationale = "Fixture partial contract"; evidence = @("tests/Tier0/Tests.cs:1"); reviewState = "reviewed"; requirements = @("not-audited"); component = "fixture partial"; uncertainties = @(); coverageEvidence = "not-in-capture" } | ConvertTo-Json -Compress
    })
    Set-FixtureFile "scripts/test-priorities.ndjson" (($policy + $partialRules) -join "`n")
    $partialPlan = Get-Plan @{ Project = @("tests/Tier0/Tier0.csproj"); Priority = @("P0") }
    $partialTier0 = $partialPlan.tests | Where-Object path -eq "tests/Tier0/Tier0.csproj"
    Assert-True (($partialTier0.declarations | Where-Object method -eq "Critical").declarationGaps -contains "partial-test-identity-requires-discovery") "A partial source family must expose that its executable identity needs discovery."
    Assert-True ($partialTier0.filter.mode -eq "unsupported-partial-executable-identity" -and $null -eq $partialTier0.filter.expression) "A partial family subset must not emit an unverified source FQN as an executable filter."
    $global:PriorityTestInvocations.Clear()
    $partialBlocked = $false
    try { & $runner -RepositoryRoot $fixture -Project "tests/Tier0/Tier0.csproj" -Priority P0 -Execute -ApprovedPath "tests/Tier0/Tier0.csproj" | Out-Null }
    catch { $partialBlocked = $_.Exception.Message -like '*no usable declaration filter*' }
    Assert-True ($partialBlocked -and $global:PriorityTestInvocations.Count -eq 0) "Partial source identity uncertainty must block before any test command starts."
    Set-FixtureFile "tests/Tier0/Tests.cs" 'namespace Cases; public class GenericTests<T> { [Xunit.Fact] public void Critical() {} } public class OtherTests { [Xunit.Fact] public void Regression() {} }'
    $genericRows = @(& (Join-Path $PSScriptRoot "Get-TestInventory.ps1") -RepositoryRoot $fixture -IncludeDeclarations | ForEach-Object { $_ | ConvertFrom-Json })
    $genericRules = @($genericRows | Where-Object { $_.kind -eq "test-declaration" -and $_.path -eq "tests/Tier0/Tier0.csproj" } | ForEach-Object {
        @{ kind = "test-declaration"; id = $_.id; path = $_.path; sourceHash = $_.sourceHash; priority = $(if ($_.method -eq "Critical") { "P0" } else { "P2" }); rationale = "Fixture generic contract"; evidence = @("tests/Tier0/Tests.cs:1"); reviewState = "reviewed"; requirements = @("not-audited"); component = "fixture generic"; uncertainties = @(); coverageEvidence = "not-in-capture" } | ConvertTo-Json -Compress
    })
    Set-FixtureFile "scripts/test-priorities.ndjson" (($policy + $genericRules) -join "`n")
    $genericPlan = Get-Plan @{ Project = @("tests/Tier0/Tier0.csproj"); Priority = @("P0") }
    $genericTier0 = $genericPlan.tests | Where-Object path -eq "tests/Tier0/Tier0.csproj"
    Assert-True (($genericTier0.declarations | Where-Object method -eq "Critical").declarationGaps -contains "generic-test-identity-requires-discovery") "A generic source family must expose that its executable identity needs discovery."
    Assert-True ($genericTier0.filter.mode -eq "unsupported-generic-executable-identity" -and $null -eq $genericTier0.filter.expression) "A generic family subset must not emit an unverified source FQN as an executable filter."
    $global:PriorityTestInvocations.Clear()
    $genericBlocked = $false
    try { & $runner -RepositoryRoot $fixture -Project "tests/Tier0/Tier0.csproj" -Priority P0 -Execute -ApprovedPath "tests/Tier0/Tier0.csproj" | Out-Null }
    catch { $genericBlocked = $_.Exception.Message -like '*no usable declaration filter*' }
    Assert-True ($genericBlocked -and $global:PriorityTestInvocations.Count -eq 0) "Generic source identity uncertainty must block before any test command starts."
    Set-FixtureFile "tests/Tier0/Tests.cs" 'namespace Cases; public class Tests { [MyFact] public void Hidden() {} [Xunit.Fact] public void Known() {} [Xunit.Fact] public void Regression() {} }'
    $customRows = @(& (Join-Path $PSScriptRoot "Get-TestInventory.ps1") -RepositoryRoot $fixture -IncludeDeclarations | ForEach-Object { $_ | ConvertFrom-Json })
    $customRules = @($customRows | Where-Object { $_.kind -eq "test-declaration" -and $_.path -eq "tests/Tier0/Tier0.csproj" } | ForEach-Object {
        @{ kind = "test-declaration"; id = $_.id; path = $_.path; sourceHash = $_.sourceHash; priority = $(if ($_.method -eq "Known") { "P0" } else { "P2" }); rationale = "Fixture custom attribute contract"; evidence = @("tests/Tier0/Tests.cs:1"); reviewState = "reviewed"; requirements = @("not-audited"); component = "fixture custom attribute"; uncertainties = @(); coverageEvidence = "not-in-capture" } | ConvertTo-Json -Compress
    })
    Set-FixtureFile "scripts/test-priorities.ndjson" (($policy + $customRules) -join "`n")
    $customPlan = Get-Plan @{ Project = @("tests/Tier0/Tier0.csproj"); Priority = @("P0") }
    $customTier0 = $customPlan.tests | Where-Object path -eq "tests/Tier0/Tier0.csproj"
    Assert-True ($customTier0.declarationGaps -contains "unresolved-test-attribute:tests/Tier0/Tests.cs:Hidden") "An unresolved test-shaped custom attribute must remain visible in the plan."
    Assert-True ($customTier0.filter.mode -eq "unsupported-unresolved-test-attribute" -and $null -eq $customTier0.filter.expression) "A project with an unresolved test-shaped attribute must not claim a complete executable subset."
    $global:PriorityTestInvocations.Clear()
    $customBlocked = $false
    try { & $runner -RepositoryRoot $fixture -Project "tests/Tier0/Tier0.csproj" -Priority P0 -Execute -ApprovedPath "tests/Tier0/Tier0.csproj" | Out-Null }
    catch { $customBlocked = $_.Exception.Message -like '*no usable declaration filter*' }
    Assert-True ($customBlocked -and $global:PriorityTestInvocations.Count -eq 0) "Unknown custom test identity must block before any test command starts."
    Set-FixtureFile "tests/Tier0/Tests.cs" 'namespace Cases; public class Tests { [Xunit.Fact] public void Critical() {} [Xunit.Theory, Xunit.InlineData(1), Xunit.InlineData(2)] public void Regression(int value) {} }'
    Set-FixtureFile "scripts/test-priorities.ndjson" (($policy + $caseRules) -join "`n")
    # The exact-family filter is now proven offline against both adapter generations
    # (see conversation_memories/coverage-based-test-selection/filter-proof.md), so a
    # supported non-overloaded subset executes filtered. The unfiltered fallback stays forbidden.
    Assert-True ($null -ne $tier0.filter -and $tier0.filter.mode -eq "subset") "A partially selected project must preview the filter it will run."
    Assert-True ($tier0.filter.expectedCount -eq 1) "The filter must carry the count to assert against, because a zero-match filter exits 0."
    Assert-True ($tier0.filter.clauses.Count -eq 1 -and $tier0.filter.clauses[0] -eq "FullyQualifiedName=Cases.Tests.Critical") "Filter clauses must be exact declaration FQNs computed from the inventory."
    Assert-True ($tier0.filter.expression -notmatch '~') "Contains-matching bleeds into sibling methods and must never be generated."
    # A subset run reconciles the families the adapter reported. The fake consumes one
    # report plan per invocation so wrong-batch and multi-TRX behavior are observable.
    function global:dotnet {
        $argv = @($args)
        $global:PriorityTestInvocations.Add($argv)
        $directoryIndex = [array]::IndexOf($argv, "--results-directory")
        if ($directoryIndex -ge 0) {
            $directory = $argv[$directoryIndex + 1]
            New-Item -ItemType Directory -Path $directory -Force | Out-Null
            $plan = @($global:PriorityTrxPlans)[$global:PriorityTrxPlanIndex]
            $global:PriorityTrxPlanIndex++
            if ($null -ne $plan) {
                $reports = if ($plan.ContainsKey("Reports")) { @($plan.Reports) } else { @($plan) }
                $fileIndex = 0
                foreach ($report in $reports) {
                    $fileIndex++
                    $relativePath = if ($report.ContainsKey("Path")) { $report.Path } else { "result-$fileIndex.trx" }
                    $trxPath = Join-Path $directory $relativePath
                    New-Item -ItemType Directory -Path (Split-Path $trxPath -Parent) -Force | Out-Null
                    $content = if ($report.ContainsKey("Content")) {
                        $report.Content
                    }
                    elseif ($report.ContainsKey("Definitions")) {
                        New-TrxDocument -Results @($report.Results) -Definitions @($report.Definitions)
                    }
                    else {
                        New-TrxDocument -Results @($report.Results)
                    }
                    [System.IO.File]::WriteAllText($trxPath, $content)
                }
            }
        }
        # An opt-in failing filter lets a fixture distinguish "the next tier never started"
        # from "the next tier ran and happened to pass".
        $filterIndex = [array]::IndexOf($argv, "--filter")
        $filterValue = if ($filterIndex -ge 0) { [string]$argv[$filterIndex + 1] } else { "" }
        if (-not [string]::IsNullOrEmpty($global:PriorityFailingFilter) -and $filterValue.Contains($global:PriorityFailingFilter)) {
            $global:LASTEXITCODE = 1
            return
        }
        $global:LASTEXITCODE = 0
    }
    Set-TrxPlans @(@(@{ Results = @(@{ Id = "critical"; Name = "Critical"; Outcome = "Passed"; Class = "Cases.Tests"; Method = "Critical" }) }))
    $global:PriorityTestInvocations.Clear()
    & $runner -RepositoryRoot $fixture -Project "tests/Tier0/Tier0.csproj" -Priority P0 -Execute -ApprovedPath "./tests/Tier0/Tier0.csproj" | Out-Null
    Assert-True ($global:PriorityTestInvocations.Count -eq 1) "An approved method subset must execute exactly once, including an equivalent repository-relative path with a leading ./ prefix."
    $subsetArgs = $global:PriorityTestInvocations[0]
    Assert-True ($subsetArgs -contains "--filter") "A method subset must never execute as an unfiltered project."
    $filterValue = $subsetArgs[[array]::IndexOf($subsetArgs, "--filter") + 1]
    Assert-True ($filterValue -eq "FullyQualifiedName=Cases.Tests.Critical") "The executed filter must select exactly the reviewed P0 family."
    Assert-True ($filterValue -notmatch '~' -and $filterValue -notmatch 'Regression') "The excluded P2 theory family must not appear in the filter."
    Set-FixtureFile "tests/Tier0/Tests.cs" 'namespace Cases; public class Tests { [Xunit.Fact] public void Critical() { throw new System.Exception(); } [Xunit.Theory, Xunit.InlineData(1), Xunit.InlineData(2)] public void Regression(int value) {} }'
    $changedBody = Get-Plan @{ Project = @("tests/Tier0/Tier0.csproj"); Priority = @("P0") }
    Assert-True ($changedBody.policyStatus -eq "stale") "Changed assertions must invalidate the old reviewed declaration policy."
    Set-FixtureFile "tests/Tier0/Tests.cs" 'namespace Cases; public class ExceptionallyLongDeclaringTypeNameForFilterLimit { [Xunit.Fact] public void Critical() {} [Xunit.Fact] public void Regression() {} }'
    $longRows = @(& (Join-Path $PSScriptRoot "Get-TestInventory.ps1") -RepositoryRoot $fixture -IncludeDeclarations | ForEach-Object { $_ | ConvertFrom-Json })
    $longRules = @($longRows | Where-Object { $_.kind -eq "test-declaration" -and $_.path -eq "tests/Tier0/Tier0.csproj" } | ForEach-Object {
        @{ kind = "test-declaration"; id = $_.id; path = $_.path; sourceHash = $_.sourceHash; priority = $(if ($_.method -eq "Critical") { "P0" } else { "P2" }); rationale = "Fixture filter-length contract"; evidence = @("tests/Tier0/Tests.cs:1"); reviewState = "reviewed"; requirements = @("not-audited"); component = "fixture filter length"; uncertainties = @(); coverageEvidence = "not-in-capture" } | ConvertTo-Json -Compress
    })
    Set-FixtureFile "scripts/test-priorities.ndjson" (($policy + $longRules) -join "`n")
    $longPlan = Get-Plan @{ Project = @("tests/Tier0/Tier0.csproj"); Priority = @("P0"); MaxFilterLength = 40 }
    $longTier0 = $longPlan.tests | Where-Object path -eq "tests/Tier0/Tier0.csproj"
    Assert-True ($longTier0.filter.mode -eq "unsupported-filter-clause-too-long" -and $longTier0.filter.clauseLength -gt 40) "One clause longer than the command budget must be refused rather than emitted unchanged."
    $global:PriorityTestInvocations.Clear()
    $longBlocked = $false
    try { & $runner -RepositoryRoot $fixture -Project "tests/Tier0/Tier0.csproj" -Priority P0 -MaxFilterLength 40 -Execute -ApprovedPath "tests/Tier0/Tier0.csproj" | Out-Null }
    catch { $longBlocked = $_.Exception.Message -like '*no usable declaration filter*' }
    Assert-True ($longBlocked -and $global:PriorityTestInvocations.Count -eq 0) "An individually oversized filter clause must block before any test command starts."
    # A large P0 selection can exceed the command-line length limit. Batching must be
    # deterministic and non-overlapping: a duplicated family would run twice and a dropped
    # one would vanish silently, because a zero-match filter exits 0.
    Set-FixtureFile "tests/Tier0/Tests.cs" 'namespace Cases; public class Tests { [Xunit.Fact] public void Critical() {} [LinuxOnlyFact("fixture platform condition")] public void Second() {} [Xunit.Theory, Xunit.InlineData(1), Xunit.InlineData(2)] public void Regression(int value) {} }'
    $batchRows = @(& (Join-Path $PSScriptRoot "Get-TestInventory.ps1") -RepositoryRoot $fixture -IncludeDeclarations | ForEach-Object { $_ | ConvertFrom-Json })
    $batchRules = @($batchRows | Where-Object { $_.kind -eq "test-declaration" -and $_.path -eq "tests/Tier0/Tier0.csproj" } | ForEach-Object {
        @{ kind = "test-declaration"; id = $_.id; path = $_.path; sourceHash = $_.sourceHash; priority = $(if ($_.method -eq "Regression") { "P2" } else { "P0" }); rationale = "Fixture batching contract"; evidence = @("tests/Tier0/Tests.cs:1"); reviewState = "reviewed"; requirements = @("not-audited"); component = "fixture batching"; uncertainties = @(); coverageEvidence = "not-in-capture" } | ConvertTo-Json -Compress
    })
    Set-FixtureFile "scripts/test-priorities.ndjson" (($policy + $batchRules) -join "`n")
    $unbatched = Get-Plan @{ Project = @("tests/Tier0/Tier0.csproj"); Priority = @("P0") }
    $unbatchedTier0 = $unbatched.tests | Where-Object path -eq "tests/Tier0/Tier0.csproj"
    Assert-True ($unbatchedTier0.filter.expectedCount -eq 2 -and $unbatchedTier0.filter.batches.Count -eq 1) "A filter within the length budget must stay a single batch."
    $batched = Get-Plan @{ Project = @("tests/Tier0/Tier0.csproj"); Priority = @("P0"); MaxFilterLength = 40 }
    $batchTier0 = $batched.tests | Where-Object path -eq "tests/Tier0/Tier0.csproj"
    Assert-True ($batchTier0.filter.batches.Count -eq 2) "An over-length filter must split into batches."
    $batchClauses = @($batchTier0.filter.batches | ForEach-Object { $_.clauses })
    Assert-True ($batchClauses.Count -eq 2 -and @($batchClauses | Sort-Object -Unique).Count -eq 2) "Batches must be non-overlapping."
    Assert-True (@(Compare-Object $batchClauses $batchTier0.filter.clauses).Count -eq 0) "Batch union must equal the whole selection: a dropped family exits 0 and looks green."
    Assert-True ((@($batchTier0.filter.batches | ForEach-Object { $_.expectedCount }) | Measure-Object -Sum).Sum -eq $batchTier0.filter.expectedCount) "Per-batch expected counts must sum to the selection."
    Set-TrxPlans @(
        @(@{ Results = @(@{ Id = "critical"; Name = "Critical"; Outcome = "Passed"; Class = "Cases.Tests"; Method = "Critical" }) }),
        @(@{ Results = @(@{ Id = "second"; Name = "Second"; Outcome = "Passed"; Class = "Cases.Tests"; Method = "Second" }) })
    )
    $global:PriorityTestInvocations.Clear()
    & $runner -RepositoryRoot $fixture -Project "tests/Tier0/Tier0.csproj" -Priority P0 -MaxFilterLength 40 -Execute -ApprovedPath "tests/Tier0/Tier0.csproj" | Out-Null
    Assert-True ($global:PriorityTestInvocations.Count -eq 2) "Each batch must execute as its own filtered command."
    $executedFilters = @($global:PriorityTestInvocations | ForEach-Object { $_[[array]::IndexOf($_, "--filter") + 1] })
    Assert-True (@($executedFilters | Sort-Object -Unique).Count -eq 2) "Executed batches must not repeat a filter."
    Assert-True (@($executedFilters | Where-Object { $_ -match 'Regression' }).Count -eq 0) "Batching must never widen the selection to an excluded family."

    # A zero-match filter exits 0, byte-identical to a passing run, so the exit code alone
    # cannot tell "ran the selection" from "ran nothing". The static expectedCount guard
    # only proves we INTENDED to run something. These check the families the adapter
    # actually reported back, which is the only evidence the selection executed.
    Set-TrxPlans @(@(@{ Results = @(
        @{ Id = "critical"; Name = "Critical"; Outcome = "Passed"; Class = "Cases.Tests"; Method = "Critical" },
        @{ Id = "second"; Name = "Second"; Outcome = "Passed"; Class = "Cases.Tests"; Method = "Second" }
    ) }))
    $global:PriorityTestInvocations.Clear()
    & $runner -RepositoryRoot $fixture -Project "tests/Tier0/Tier0.csproj" -Priority P0 -Execute -ApprovedPath "tests/Tier0/Tier0.csproj" | Out-Null
    $countedArgs = $global:PriorityTestInvocations[0]
    Assert-True ($countedArgs -contains "--results-directory" -and @($countedArgs | Where-Object { $_ -like "trx*" }).Count -eq 1) "Asserting the executed selection needs a structured result, not a parsed console summary."

    # The filter matched nothing, or matched a renamed family: the run still exits 0.
    Set-TrxPlans @(@(@{ Results = @(@{ Id = "critical"; Name = "Critical"; Outcome = "Passed"; Class = "Cases.Tests"; Method = "Critical" }) }))
    $missed = $false
    try { & $runner -RepositoryRoot $fixture -Project "tests/Tier0/Tier0.csproj" -Priority P0 -Execute -ApprovedPath "tests/Tier0/Tier0.csproj" | Out-Null }
    catch { $missed = $_.Exception.Message -like '*Selected but never reported*' }
    Assert-True $missed "A selected family that never reported a result must fail the run, because a zero-match filter exits 0 and looks green."

    # The opposite direction: the adapter ran a family the selection excluded.
    Set-TrxPlans @(@(@{ Results = @(
        @{ Id = "critical"; Name = "Critical"; Outcome = "Passed"; Class = "Cases.Tests"; Method = "Critical" },
        @{ Id = "second"; Name = "Second"; Outcome = "Passed"; Class = "Cases.Tests"; Method = "Second" },
        @{ Id = "regression"; Name = "Regression(value: 1)"; Outcome = "Passed"; Class = "Cases.Tests"; Method = "Regression" }
    ) }))
    $bled = $false
    try { & $runner -RepositoryRoot $fixture -Project "tests/Tier0/Tier0.csproj" -Priority P0 -Execute -ApprovedPath "tests/Tier0/Tier0.csproj" | Out-Null }
    catch { $bled = $_.Exception.Message -like '*Reported but not selected*' }
    Assert-True $bled "A family outside the selection reporting a result must fail the run: the filter widened."

    # Theory-style display suffixes do not change the definition's exact family identity.
    Set-TrxPlans @(@(@{ Results = @(
        @{ Id = "critical"; Name = "Critical"; Outcome = "Passed"; Class = "Cases.Tests"; Method = "Critical" },
        @{ Id = "second-1"; Name = "Second(value: 1)"; Outcome = "Passed"; Class = "Cases.Tests"; Method = "Second" },
        @{ Id = "second-2"; Name = "Second(value: 2)"; Outcome = "Passed"; Class = "Cases.Tests"; Method = "Second" }
    ) }))
    $rowsOk = $true
    try { & $runner -RepositoryRoot $fixture -Project "tests/Tier0/Tier0.csproj" -Priority P0 -Execute -ApprovedPath "tests/Tier0/Tier0.csproj" | Out-Null }
    catch { $rowsOk = $false }
    Assert-True $rowsOk "Parameterized display suffixes must reconcile through the exact test definition family."

    # A compatibility fallback is permitted only when a bare result identifies one selected family.
    $bareXml = New-TrxDocument -Results @(
        @{ Name = "Critical"; Outcome = "Passed" },
        @{ Name = "Second"; Outcome = "Passed" }
    ) -WithoutDefinitions
    Set-TrxPlans @(@(@{ Content = $bareXml }))
    $bareOk = $true
    try { & $runner -RepositoryRoot $fixture -Project "tests/Tier0/Tier0.csproj" -Priority P0 -Execute -ApprovedPath "tests/Tier0/Tier0.csproj" | Out-Null }
    catch { $bareOk = $false }
    Assert-True $bareOk "An unambiguous genuinely bare method name from an older adapter must reconcile to its selected declaration."

    $dottedXml = New-TrxDocument -Results @(
        @{ Name = "Critical"; Outcome = "Passed" },
        @{ Name = "Other.Type.Second"; Outcome = "Passed" }
    ) -WithoutDefinitions
    Set-TrxPlans @(@(@{ Content = $dottedXml }))
    $dottedLookalike = $false
    try { & $runner -RepositoryRoot $fixture -Project "tests/Tier0/Tier0.csproj" -Priority P0 -Execute -ApprovedPath "tests/Tier0/Tier0.csproj" | Out-Null }
    catch { $dottedLookalike = $_.Exception.Message -like '*Reported but not selected*' }
    Assert-True $dottedLookalike "A definitionless dotted display identity must not be reduced to a bare selected method name."

    # Definitions take precedence over a lookalike display name.
    Set-TrxPlans @(@(@{ Results = @(
        @{ Id = "critical"; Name = "Critical"; Outcome = "Passed"; Class = "Cases.Tests"; Method = "Critical" },
        @{ Id = "second"; Name = "Second"; Outcome = "Passed"; Class = "Cases.Tests"; Method = "Second" },
        @{ Id = "lookalike"; Name = "Second"; Outcome = "Passed"; Class = "Other.Suite"; Method = "Second" }
    ) }))
    $lookalike = $false
    try { & $runner -RepositoryRoot $fixture -Project "tests/Tier0/Tier0.csproj" -Priority P0 -Execute -ApprovedPath "tests/Tier0/Tier0.csproj" | Out-Null }
    catch { $lookalike = $_.Exception.Message -like '*Reported but not selected*' }
    Assert-True $lookalike "Definition identity must not absorb another class with the same method name."

    # A present testId is authoritative. Missing its definition is structural corruption,
    # not permission to reinterpret a display name.
    $danglingXml = New-TrxDocument -Results @(
        @{ Id = "critical"; Name = "Critical"; Outcome = "Passed" },
        @{ Id = "second"; Name = "Second"; Outcome = "Passed" }
    ) -WithoutDefinitions
    Set-TrxPlans @(@(@{ Content = $danglingXml }))
    $dangling = $false
    try { & $runner -RepositoryRoot $fixture -Project "tests/Tier0/Tier0.csproj" -Priority P0 -Execute -ApprovedPath "tests/Tier0/Tier0.csproj" | Out-Null }
    catch { $dangling = $_.Exception.Message -like '*testId*has no usable TestDefinition*' }
    Assert-True $dangling "A result testId without a usable definition must fail instead of falling back to its display name."

    $duplicateDefinitionXml = New-TrxDocument -Results @(
        @{ Id = "critical"; Name = "Critical"; Outcome = "Passed" },
        @{ Id = "second"; Name = "Second"; Outcome = "Passed" }
    ) -Definitions @(
        @{ Id = "critical"; Class = "Cases.Tests"; Method = "Critical" },
        @{ Id = "critical"; Class = "Other.Suite"; Method = "Critical" },
        @{ Id = "second"; Class = "Cases.Tests"; Method = "Second" }
    )
    Set-TrxPlans @(@(@{ Content = $duplicateDefinitionXml }))
    $duplicateDefinition = $false
    try { & $runner -RepositoryRoot $fixture -Project "tests/Tier0/Tier0.csproj" -Priority P0 -Execute -ApprovedPath "tests/Tier0/Tier0.csproj" | Out-Null }
    catch { $duplicateDefinition = $_.Exception.Message -like '*conflicting TestDefinitions*' }
    Assert-True $duplicateDefinition "Conflicting definitions for one testId must fail instead of using the last definition."

    # Reconciliation is per batch. Reporting both families in batch 1 cannot satisfy batch 2.
    Set-TrxPlans @(
        @(@{ Results = @(
            @{ Id = "critical"; Name = "Critical"; Outcome = "Passed"; Class = "Cases.Tests"; Method = "Critical" },
            @{ Id = "second"; Name = "Second"; Outcome = "Passed"; Class = "Cases.Tests"; Method = "Second" }
        ) }),
        @(@{ Results = @() })
    )
    $wrongBatch = $false
    try { & $runner -RepositoryRoot $fixture -Project "tests/Tier0/Tier0.csproj" -Priority P0 -MaxFilterLength 40 -Execute -ApprovedPath "tests/Tier0/Tier0.csproj" | Out-Null }
    catch {
        $wrongBatch =
            $_.Exception.Message -like '*batch 1*' -and
            $_.Exception.Message -like '*Reported but not selected*'
    }
    Assert-True $wrongBatch "A family emitted only in another batch must fail that batch's reported-but-not-selected reconciliation."

    # All recursively emitted TRX files contribute to one batch.
    Set-TrxPlans @(@{ Reports = @(
        @{ Path = "net8.0/results.trx"; Results = @(@{ Id = "critical"; Name = "Critical"; Outcome = "Passed"; Class = "Cases.Tests"; Method = "Critical" }) },
        @{ Path = "net9.0/results.trx"; Results = @(@{ Id = "second"; Name = "Second"; Outcome = "Passed"; Class = "Cases.Tests"; Method = "Second" }) }
    ) })
    $multiTrx = $true
    $multiTrxError = $null
    try { & $runner -RepositoryRoot $fixture -Project "tests/Tier0/Tier0.csproj" -Priority P0 -Execute -ApprovedPath "tests/Tier0/Tier0.csproj" | Out-Null }
    catch { $multiTrx = $false; $multiTrxError = $_.Exception.Message }
    Assert-True $multiTrx "Every framework-scoped TRX emitted for a batch must be consumed. Error: $multiTrxError"

    Set-TrxPlans @(@(@{ Content = '<not-xml' }))
    $malformed = $false
    try { & $runner -RepositoryRoot $fixture -Project "tests/Tier0/Tier0.csproj" -Priority P0 -Execute -ApprovedPath "tests/Tier0/Tier0.csproj" | Out-Null }
    catch { $malformed = $_.Exception.Message -like '*malformed TRX*' }
    Assert-True $malformed "Malformed TRX must fail with an explicit reconciliation error."

    Set-TrxPlans @(@())
    $missingTrx = $false
    try { & $runner -RepositoryRoot $fixture -Project "tests/Tier0/Tier0.csproj" -Priority P0 -Execute -ApprovedPath "tests/Tier0/Tier0.csproj" | Out-Null }
    catch { $missingTrx = $_.Exception.Message -like '*wrote no TRX*' }
    Assert-True $missingTrx "A successful native exit with no TRX must fail closed."

    $noResultsXml = New-TrxDocument -Results @() -WithoutResults
    Set-TrxPlans @(@(@{ Content = $noResultsXml }))
    $missingResults = $false
    try { & $runner -RepositoryRoot $fixture -Project "tests/Tier0/Tier0.csproj" -Priority P0 -Execute -ApprovedPath "tests/Tier0/Tier0.csproj" | Out-Null }
    catch { $missingResults = $_.Exception.Message -like '*has no Results*' }
    Assert-True $missingResults "A TRX without a Results node must fail explicitly."

    # A result proves reported execution only for this explicit terminal-outcome allowlist.
    foreach ($reportedOutcome in @("Failed", "Timeout", "Aborted")) {
        Set-TrxPlans @(@(@{ Results = @(
            @{ Id = "critical"; Name = "Critical"; Outcome = $reportedOutcome; Class = "Cases.Tests"; Method = "Critical" },
            @{ Id = "second"; Name = "Second"; Outcome = "Passed"; Class = "Cases.Tests"; Method = "Second" }
        ) }))
        $reportedOutcomeAccepted = $true
        try { & $runner -RepositoryRoot $fixture -Project "tests/Tier0/Tier0.csproj" -Priority P0 -Execute -ApprovedPath "tests/Tier0/Tier0.csproj" | Out-Null }
        catch { $reportedOutcomeAccepted = $false }
        Assert-True $reportedOutcomeAccepted "$reportedOutcome must count as a reported execution outcome."
    }

    Set-TrxPlans @(@(@{ Results = @(
        @{ Id = "critical"; Name = "Critical"; Outcome = "Passed"; Class = "Cases.Tests"; Method = "Critical" },
        @{ Id = "second"; Name = "Second"; Outcome = "NotExecuted"; Class = "Cases.Tests"; Method = "Second" }
    ) }))
    $declaredNotExecutedAccepted = $true
    try { & $runner -RepositoryRoot $fixture -Project "tests/Tier0/Tier0.csproj" -Priority P0 -Execute -ApprovedPath "tests/Tier0/Tier0.csproj" | Out-Null }
    catch { $declaredNotExecutedAccepted = $false }
    Assert-True $declaredNotExecutedAccepted "NotExecuted must count as an expected reported skip only for a family with an explicit inventory skip condition."

    Set-FixtureFile "tests/Tier0/Tests.cs" 'namespace Cases; public class Tests { [Xunit.Fact] public void Critical() {} [Xunit.Fact] public void Second() {} [Xunit.Theory, Xunit.InlineData(1), Xunit.InlineData(2)] public void Regression(int value) {} }'
    $undeclaredRows = @(& (Join-Path $PSScriptRoot "Get-TestInventory.ps1") -RepositoryRoot $fixture -IncludeDeclarations | ForEach-Object { $_ | ConvertFrom-Json })
    $undeclaredRules = @($undeclaredRows | Where-Object { $_.kind -eq "test-declaration" -and $_.path -eq "tests/Tier0/Tier0.csproj" } | ForEach-Object {
        @{ kind = "test-declaration"; id = $_.id; path = $_.path; sourceHash = $_.sourceHash; priority = $(if ($_.method -eq "Regression") { "P2" } else { "P0" }); rationale = "Fixture undeclared skip contract"; evidence = @("tests/Tier0/Tests.cs:1"); reviewState = "reviewed"; requirements = @("not-audited"); component = "fixture batching"; uncertainties = @(); coverageEvidence = "not-in-capture" } | ConvertTo-Json -Compress
    })
    Set-FixtureFile "scripts/test-priorities.ndjson" (($policy + $undeclaredRules) -join "`n")
    Set-TrxPlans @(@(@{ Results = @(
        @{ Id = "critical"; Name = "Critical"; Outcome = "Passed"; Class = "Cases.Tests"; Method = "Critical" },
        @{ Id = "second"; Name = "Second"; Outcome = "NotExecuted"; Class = "Cases.Tests"; Method = "Second" }
    ) }))
    $notExecuted = $false
    try { & $runner -RepositoryRoot $fixture -Project "tests/Tier0/Tier0.csproj" -Priority P0 -Execute -ApprovedPath "tests/Tier0/Tier0.csproj" | Out-Null }
    catch { $notExecuted = $_.Exception.Message -like '*NotExecuted*' }
    Assert-True $notExecuted "NotExecuted without an explicit inventory skip condition must remain fail-closed."
    Set-FixtureFile "tests/Tier0/Tests.cs" 'namespace Cases; public class Tests { [Xunit.Fact] public void Critical() {} [LinuxOnlyFact("fixture platform condition")] public void Second() {} [Xunit.Theory, Xunit.InlineData(1), Xunit.InlineData(2)] public void Regression(int value) {} }'
    Set-FixtureFile "scripts/test-priorities.ndjson" (($policy + $batchRules) -join "`n")

    Set-TrxPlans @(@(@{ Results = @(
        @{ Id = "critical"; Name = "Critical"; Outcome = "Passed"; Class = "Cases.Tests"; Method = "Critical" },
        @{ Id = "second"; Name = "Second"; Outcome = "Inconclusive"; Class = "Cases.Tests"; Method = "Second" }
    ) }))
    $unsupportedOutcome = $false
    try { & $runner -RepositoryRoot $fixture -Project "tests/Tier0/Tier0.csproj" -Priority P0 -Execute -ApprovedPath "tests/Tier0/Tier0.csproj" | Out-Null }
    catch { $unsupportedOutcome = $_.Exception.Message -like "*unsupported TRX outcome 'Inconclusive'*" }
    Assert-True $unsupportedOutcome "An outcome outside the explicit allowlist must fail closed."

    # Two selected classes can share a bare method; fallback must reject the ambiguity.
    Set-FixtureFile "tests/Tier0/Tests.cs" 'namespace Cases; public class First { [Xunit.Fact] public void Same() {} } public class Second { [Xunit.Fact] public void Same() {} } public class Excluded { [Xunit.Fact] public void Other() {} }'
    $ambiguousRows = @(& (Join-Path $PSScriptRoot "Get-TestInventory.ps1") -RepositoryRoot $fixture -IncludeDeclarations | ForEach-Object { $_ | ConvertFrom-Json })
    $ambiguousRules = @($ambiguousRows | Where-Object { $_.kind -eq "test-declaration" -and $_.path -eq "tests/Tier0/Tier0.csproj" } | ForEach-Object {
        @{ kind = "test-declaration"; id = $_.id; path = $_.path; sourceHash = $_.sourceHash; priority = $(if ($_.method -eq "Same") { "P0" } else { "P2" }); rationale = "Fixture ambiguity contract"; evidence = @("tests/Tier0/Tests.cs:1"); reviewState = "reviewed"; requirements = @("not-audited"); component = "fixture ambiguity"; uncertainties = @(); coverageEvidence = "not-in-capture" } | ConvertTo-Json -Compress
    })
    Set-FixtureFile "scripts/test-priorities.ndjson" (($policy + $ambiguousRules) -join "`n")
    $ambiguousXml = New-TrxDocument -Results @(@{ Name = "Same"; Outcome = "Passed" }) -WithoutDefinitions
    Set-TrxPlans @(@(@{ Content = $ambiguousXml }))
    $ambiguous = $false
    try { & $runner -RepositoryRoot $fixture -Project "tests/Tier0/Tier0.csproj" -Priority P0 -Execute -ApprovedPath "tests/Tier0/Tier0.csproj" | Out-Null }
    catch { $ambiguous = $_.Exception.Message -like '*ambiguous bare result*' }
    Assert-True $ambiguous "A bare method shared by two selected classes must fail closed."

    # Tiered inner loop: approve exactly what the preview selected, then walk tiers in order.
    Set-FixtureFile "tests/Tier0/Tests.cs" 'namespace Cases; public class Tests { [Xunit.Fact] public void Critical() {} [Xunit.Theory, Xunit.InlineData(1), Xunit.InlineData(2)] public void Regression(int value) {} }'
    Set-FixtureFile "scripts/test-priorities.ndjson" (($policy + $caseRules) -join "`n")
    $global:PriorityFailingFilter = $null
    $global:PriorityTestInvocations.Clear()
    Set-TrxPlans @(@(@{ Results = @(@{ Id = "critical"; Name = "Critical"; Outcome = "Passed"; Class = "Cases.Tests"; Method = "Critical" }) }))
    & $runner -RepositoryRoot $fixture -Project "tests/Tier0/Tier0.csproj" -Priority P0 -Execute -ApproveSelectedProjects | Out-Null
    Assert-True ($global:PriorityTestInvocations.Count -eq 1) "ApproveSelectedProjects must satisfy the approval gate for exactly the selected surfaces without a hand-listed ApprovedPath."

    # Approving the selection is not approving everything: an unselected surface stays out.
    $global:PriorityTestInvocations.Clear()
    Set-TrxPlans @(
        @(@{ Results = @(@{ Id = "critical"; Name = "Critical"; Outcome = "Passed"; Class = "Cases.Tests"; Method = "Critical" }) }),
        @(@{ Results = @(@{ Id = "regression"; Name = "Regression"; Outcome = "Passed"; Class = "Cases.Tests"; Method = "Regression" }) })
    )
    & $runner -RepositoryRoot $fixture -Project "tests/Tier0/Tier0.csproj" -Escalate P0, P2 -Execute -ApproveSelectedProjects | Out-Null
    Assert-True ($global:PriorityTestInvocations.Count -eq 2) "Escalation must run one command per requested tier."
    $escalationFilters = @($global:PriorityTestInvocations | ForEach-Object { $_[[array]::IndexOf($_, "--filter") + 1] })
    Assert-True (
        $escalationFilters[0] -ceq "FullyQualifiedName=Cases.Tests.Critical" -and
        $escalationFilters[1] -ceq "FullyQualifiedName=Cases.Tests.Regression"
    ) "Escalation must run the requested tiers in the requested order, not as one merged selection."

    # The distinguishing case: a failing earlier tier must prevent the later tier entirely.
    $global:PriorityFailingFilter = "Cases.Tests.Critical"
    $global:PriorityTestInvocations.Clear()
    Set-TrxPlans @(
        @(@{ Results = @(@{ Id = "critical"; Name = "Critical"; Outcome = "Passed"; Class = "Cases.Tests"; Method = "Critical" }) }),
        @(@{ Results = @(@{ Id = "regression"; Name = "Regression"; Outcome = "Passed"; Class = "Cases.Tests"; Method = "Regression" }) })
    )
    $escalationStopped = $false
    try { & $runner -RepositoryRoot $fixture -Project "tests/Tier0/Tier0.csproj" -Escalate P0, P2 -Execute -ApproveSelectedProjects | Out-Null }
    catch { $escalationStopped = $_.Exception.Message -like '*failed with exit 1*' }
    Assert-True ($escalationStopped -and $global:PriorityTestInvocations.Count -eq 1) "A failing tier must stop the escalation before the next tier starts."
    $global:PriorityFailingFilter = $null

    # A tier with no work HERE is not a failure. Tier0 declares only P0 and P2 families, so P1
    # selects nothing; the documented P0,P1,P2 loop would be unusable on any component without a
    # family in an early tier if that emptiness aborted the walk.
    $global:PriorityTestInvocations.Clear()
    Set-TrxPlans @(@(@{ Results = @(@{ Id = "regression"; Name = "Regression"; Outcome = "Passed"; Class = "Cases.Tests"; Method = "Regression" }) }))
    & $runner -RepositoryRoot $fixture -Project "tests/Tier0/Tier0.csproj" -Escalate P1, P2 -Execute -ApproveSelectedProjects | Out-Null
    Assert-True ($global:PriorityTestInvocations.Count -eq 1) "An empty early tier must be bypassed instead of aborting the escalation."
    $bypassFilter = $global:PriorityTestInvocations[0][[array]::IndexOf($global:PriorityTestInvocations[0], "--filter") + 1]
    Assert-True ($bypassFilter -ceq "FullyQualifiedName=Cases.Tests.Regression") "The tier after an empty one must still run its own selection."

    # The bypass belongs to escalation only. Asking for one empty tier directly is still an error,
    # because there the emptiness is the answer to the question the caller asked.
    $standaloneEmpty = $false
    try { & $runner -RepositoryRoot $fixture -Project "tests/Tier0/Tier0.csproj" -Priority P1 -Execute -ApproveSelectedProjects | Out-Null }
    catch { $standaloneEmpty = $_.Exception.Message -like '*selection is empty*' }
    Assert-True $standaloneEmpty "A standalone run whose selection is empty must still fail."

    $escalationPreview = @(& $runner -RepositoryRoot $fixture -Project "tests/Tier0/Tier0.csproj" -Escalate P0, P2 | ConvertFrom-Json)
    Assert-True (
        $escalationPreview.Count -eq 2 -and
        ($escalationPreview[0].requestedPriorities -contains "P0") -and
        ($escalationPreview[1].requestedPriorities -contains "P2")
    ) "An escalation preview must return one ordered plan per tier without executing anything."

    $conflicting = $false
    try { & $runner -RepositoryRoot $fixture -Escalate P0 -Priority P1 | Out-Null }
    catch { $conflicting = $_.Exception.Message -like '*not both*' }
    Assert-True $conflicting "Escalate and Priority must not silently disagree about which tiers to run."

    $duplicateTiers = $false
    try { & $runner -RepositoryRoot $fixture -Escalate P0, P0 | Out-Null }
    catch { $duplicateTiers = $_.Exception.Message -like '*once*' }
    Assert-True $duplicateTiers "A repeated tier must be rejected rather than silently run twice."

    Write-Output "PASS: component scopes, case previews, priority composition, consumer closure, policy fallback, execution preflight, exact-family filters, filter batching, executed-selection reconciliation, tier escalation and native failures."
}
finally {
    foreach ($name in @("dotnet", "pwsh", "python", "npm")) { Remove-Item "Function:\$name" -ErrorAction SilentlyContinue }
    foreach ($name in @("PriorityTestInvocations", "PriorityTrxPlans", "PriorityTrxPlanIndex", "PriorityFailingFilter")) {
        Remove-Variable $name -Scope Global -ErrorAction SilentlyContinue
    }
    Remove-Item -LiteralPath $fixture -Recurse -Force
}
