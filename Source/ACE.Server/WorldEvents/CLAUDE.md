# Source/ACE.Server/WorldEvents rules

Loaded when you Read a file under this folder.

**`WorldEvent.cs` is token-censused.** `WorldEventCoreGoalAgnosticTests` (`Source/ACE.Server.Tests/WorldEventCoreGoalAgnosticTests.cs:18-21`) counts every identifier-like token containing "hold" or "protect" (any case, string literals included) in `Source/ACE.Server/WorldEvents/WorldEvent.cs`, and the count must EQUAL its allowlist. A new member there whose name merely contains `Hold` fails the tests: rename it (`WithholdsRewardFrom` became `ExcludesFromRewards`), or put goal code in a `WorldEvent.*.cs` partial.
