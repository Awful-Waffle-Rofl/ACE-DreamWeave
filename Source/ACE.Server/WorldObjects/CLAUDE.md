# Source/ACE.Server/WorldObjects rules

Loaded when you Read a file under this folder.

**The reward-block call `IsRewardlessDeath(IsPuzzleAmbush, IsBattleDeathUnearned)` in `Creature_Death.cs` is pinned as literal text by four unrelated test classes:** `PuzzleGateAmbushRewardTests.cs:44` and `:74`, `JewelryResolveTests.cs:46`, `WeaponModPetKillTests.cs:93` and `BattleSideTaggingTests.cs:451`. Adding an argument or renaming either operand breaks all four: update them together, and `git grep` the test tree for `IsRewardlessDeath` before you touch the call.

**A new engine-side file needs a World Events allowlist entry.** `WorldEventHooksCallSiteTests` (`Source/ACE.Server.Tests/WorldEventHooksCallSiteTests.cs:45`) fails on any World Events token in engine code outside its `Allowlist`, typically a new `Creature` partial (this applies to engine files in other folders too). Add an entry `(path, token, count, why)`: token `"*"` with count `-1` allows every World Events token in that file (`:52-55`); a named token with a count requires exactly that many uses (`:143-148`). Prefer the named form for a small partial. Run this class alone right after any engine-side edit, because the new class's own tests pass without it.
