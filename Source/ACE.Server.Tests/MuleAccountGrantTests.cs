using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;

using Microsoft.EntityFrameworkCore;
using Microsoft.VisualStudio.TestTools.UnitTesting;

using ACE.Database;
using ACE.Database.Models.Shard;
using ACE.Entity.Enum;
using ACE.Server.Command.Handlers;
using ACE.Server.Entity.AccountVault;
using ACE.Server.Managers;
using ACE.Server.Tests.ThreadDungeons;
using ACE.Server.WorldObjects;

namespace ACE.Server.Tests
{
    /// <summary>
    /// A vault grant is ACCOUNT-WIDE: the row names the character the owner typed and covers every character on
    /// that character's account (VaultGrantRules). Driven through the real AccountVaultStore over the fake
    /// backend and world; the world's <c>Characters</c> map stands in for PlayerManager's roster, so removing a
    /// character from it is a deleted character and account id 0 is a failed account read.
    /// </summary>
    [TestClass]
    public class MuleAccountGrantTests
    {
        private const uint OwnerAccount = 5601;
        private const uint GranteeAccount = 5602;
        private const uint StrangerAccount = 5603;

        private const uint OwnerCharacter = 0x56000001;
        private const uint OwnerAlt = 0x56000002;
        private const uint MainCharacter = 0x56000003;
        private const uint AltCharacter = 0x56000004;
        private const uint StrangerCharacter = 0x56000005;

        private static readonly VaultActor Owner = new VaultActor(OwnerAccount, OwnerCharacter, "Vaultowner");
        private static readonly VaultActor Main = new VaultActor(GranteeAccount, MainCharacter, "Mainchar");
        private static readonly VaultActor Alt = new VaultActor(GranteeAccount, AltCharacter, "Altchar");
        private static readonly VaultActor Stranger = new VaultActor(StrangerAccount, StrangerCharacter, "Stranger");

        private FakeVaultBackend backend;
        private FakeVaultWorld world;
        private AccountVaultStore store;

        [TestInitialize]
        public void Setup()
        {
            Assert.IsTrue(PropertyManager.ModifyLong("account_vault_entry_cap", 100000));
            Assert.IsTrue(PropertyManager.ModifyLong("account_vault_landblock",
                DefaultPropertyManager.DefaultLongProperties["account_vault_landblock"].Item));
            VaultClassTestConfig.Seed();

            backend = new FakeVaultBackend();
            world = new FakeVaultWorld();
            store = new AccountVaultStore(OwnerAccount, backend, world);

            Character("Vaultowner", OwnerCharacter, OwnerAccount);
            Character("Vaultalt", OwnerAlt, OwnerAccount);
            Character("Mainchar", MainCharacter, GranteeAccount);
            Character("Altchar", AltCharacter, GranteeAccount);
            Character("Stranger", StrangerCharacter, StrangerAccount);
        }

        // ---------------------------------------------------------------- helpers

        private void Character(string name, uint guid, uint accountId) => world.Characters[name] = (guid, name, accountId);

        private AccountVaultGrant Row(string name, uint guid, bool canWithdraw)
        {
            var row = new AccountVaultGrant
            {
                Id = (uint)(100 + backend.Grants.Count),
                OwnerAccountId = OwnerAccount,
                GranteeCharacterGuid = guid,
                GranteeCharacterName = name,
                CanWithdraw = canWithdraw,
                GrantedAt = DateTime.UtcNow,
            };
            backend.Grants.Add(row);
            return row;
        }

        private VaultAccess AccessOf(VaultActor actor)
        {
            Assert.IsTrue(store.TryGetAccess(actor, out var access, out var reason), reason);
            return access;
        }

        private bool Grant(string name, bool canWithdraw, out bool changed, out string reason)
        {
            var ok = false;
            var didChange = false;
            string why = null;
            store.Enqueue(() => ok = store.TryGrantCore(Owner, name, canWithdraw, out _, out didChange, out why));
            changed = didChange;
            reason = why;
            return ok;
        }

        private bool Revoke(string name, out string canonicalName, out bool accountWide, out string reason)
        {
            var ok = false;
            var wide = false;
            string canonical = null;
            string why = null;
            store.Enqueue(() => ok = store.TryRevokeCore(Owner, name, out canonical, out wide, out why));
            canonicalName = canonical;
            accountWide = wide;
            reason = why;
            return ok;
        }

        private void DepositAsOwner()
        {
            var ok = false;
            string reason = null;
            store.Enqueue(() => ok = store.TryDeposit(FakeVaultWorld.MakeStack(9601, 1, 100), Owner, out reason));
            Assert.IsTrue(ok, reason);
        }

        private bool WithdrawFirst(VaultActor actor, out string reason)
        {
            var entry = store.GetEntries(0, int.MaxValue).First();
            var ok = false;
            string why = null;
            store.Enqueue(() => ok = store.TryWithdraw(entry, 0, actor, out _, out why));
            reason = why;
            return ok;
        }

        private int LogCount(AccountVaultAction action) => backend.Logs.Count(l => l.Action == (int)action);

        // ---------------------------------------------------------------- 1: every character on the account

        [TestMethod]
        public void AGrant_CoversEveryCharacterOnTheNamedCharactersAccount_AndNoOneElse()
        {
            Assert.IsTrue(Grant("Mainchar", false, out _, out var reason), reason);

            Assert.AreEqual(VaultAccess.Deposit, AccessOf(Main));
            Assert.AreEqual(VaultAccess.Deposit, AccessOf(Alt));
            Assert.AreEqual(VaultAccess.None, AccessOf(Stranger));
        }

        /// <summary>A row written before this change becomes account-wide the same way, and an alt can really move items.</summary>
        [TestMethod]
        public void AnExistingRow_LetsAnAltDepositAndWithdraw_AndTheAuditNamesTheAlt()
        {
            DepositAsOwner();
            Row("Mainchar", MainCharacter, canWithdraw: true);

            var deposited = false;
            string depositReason = null;
            store.Enqueue(() => deposited = store.TryDeposit(FakeVaultWorld.MakeStack(9602, 1, 100), Alt, out depositReason));
            Assert.IsTrue(deposited, depositReason);

            Assert.IsTrue(WithdrawFirst(Alt, out var reason), reason);

            var withdraw = backend.Logs.Single(l => l.Action == (int)AccountVaultAction.Withdraw);
            Assert.AreEqual(AltCharacter, withdraw.ActorCharacterGuid, "the audit row records the character that acted");
        }

        [TestMethod]
        public void AnAltOfADepositOnlyGrantee_IsRefusedAWithdraw()
        {
            DepositAsOwner();
            Row("Mainchar", MainCharacter, canWithdraw: false);

            Assert.IsFalse(WithdrawFirst(Alt, out _));
            Assert.AreEqual(0, LogCount(AccountVaultAction.Withdraw));
        }

        /// <summary>One grant read per authorization, and the account comes from the roster, not a second query.</summary>
        [TestMethod]
        public void Authorization_ReadsTheGrantListOnce_HoweverManyRowsThereAre()
        {
            Row("Stranger", StrangerCharacter, true);
            Row("Mainchar", MainCharacter, false);
            backend.GrantReads = 0;

            Assert.AreEqual(VaultAccess.Deposit, AccessOf(Alt));

            Assert.AreEqual(1, backend.GrantReads);
        }

        // ---------------------------------------------------------------- 2: revoke by any character

        [TestMethod]
        public void Revoke_ByAnAltsName_RemovesTheWholeAccountsAccess()
        {
            Row("Mainchar", MainCharacter, true);
            Row("Stranger", StrangerCharacter, false);

            Assert.IsTrue(Revoke("altchar", out var canonical, out var accountWide, out var reason), reason);

            Assert.AreEqual("Altchar", canonical, "the typed character, never the name on the removed row");
            Assert.IsTrue(accountWide);
            Assert.AreEqual(VaultAccess.None, AccessOf(Main));
            Assert.AreEqual(VaultAccess.None, AccessOf(Alt));
            Assert.AreEqual(VaultAccess.Deposit, AccessOf(Stranger), "another account's grant is untouched");
            Assert.AreEqual(1, LogCount(AccountVaultAction.Revoke));
            Assert.AreEqual(OwnerCharacter, backend.Logs.Single(l => l.Action == (int)AccountVaultAction.Revoke).ActorCharacterGuid);
        }

        [TestMethod]
        public void Revoke_RemovesEveryRowOfTheAccount()
        {
            Row("Mainchar", MainCharacter, false);
            Row("Altchar", AltCharacter, true);

            Assert.IsTrue(Revoke("Mainchar", out _, out _, out var reason), reason);

            Assert.AreEqual(0, backend.Grants.Count);
            Assert.AreEqual(2, LogCount(AccountVaultAction.Revoke));
        }

        /// <summary>A deleted character no longer resolves, so its row is found by the stored name, and takes no other row with it.</summary>
        [TestMethod]
        public void Revoke_ByADeletedCharactersStoredName_RemovesThatRow()
        {
            Row("Gonechar", 0x56000099, true);
            Row("Stranger", StrangerCharacter, false);

            Assert.IsTrue(Revoke("gonechar", out var canonical, out var accountWide, out var reason), reason);

            Assert.AreEqual("Gonechar", canonical);
            Assert.IsFalse(accountWide, "its account is not known, so nothing is claimed about the account");
            CollectionAssert.AreEqual(new[] { StrangerCharacter }, backend.Grants.Select(g => g.GranteeCharacterGuid).ToArray());
        }

        /// <summary>A row whose stored name is stale (renamed) still takes its whole account when revoked by that name.</summary>
        [TestMethod]
        public void Revoke_ByARenamedCharactersStoredName_RemovesThatAccountsRows()
        {
            Row("Oldname", MainCharacter, true);
            Row("Altchar", AltCharacter, true);

            Assert.IsTrue(Revoke("Oldname", out _, out var accountWide, out var reason), reason);

            Assert.IsTrue(accountWide);
            Assert.AreEqual(0, backend.Grants.Count);
        }

        [TestMethod]
        public void Revoke_OfAnAccountWithNoGrant_IsRefused_AndRemovesNothing()
        {
            Row("Stranger", StrangerCharacter, false);

            Assert.IsFalse(Revoke("Altchar", out var canonical, out _, out var reason));

            Assert.IsNull(canonical);
            Assert.AreEqual("Altchar does not have access to your vault.", reason);
            Assert.AreEqual(1, backend.Grants.Count);
        }

        [TestMethod]
        public void Revoke_OnAFailedRead_IsRefused_AndRemovesNothing()
        {
            Row("Mainchar", MainCharacter, true);
            backend.FailGrantRead = true;

            Assert.IsFalse(Revoke("Mainchar", out _, out _, out var reason));

            Assert.AreEqual(AccountVaultStore.UnavailableMessage, reason);
            Assert.AreEqual(1, backend.Grants.Count);
        }

        // ---------------------------------------------------------------- 3: never a second row

        [TestMethod]
        public void GrantingASecondCharacter_OnTheSameTerms_ChangesNothing()
        {
            Assert.IsTrue(Grant("Mainchar", true, out _, out _));
            var upserts = backend.UpsertGrantCalls;

            Assert.IsTrue(Grant("Altchar", true, out var changed, out var reason), reason);

            Assert.IsFalse(changed);
            Assert.AreEqual(upserts, backend.UpsertGrantCalls);
            Assert.AreEqual(1, backend.Grants.Count);
            Assert.AreEqual(1, LogCount(AccountVaultAction.Grant));
        }

        [TestMethod]
        [DataRow(false, true, DisplayName = "upgrade")]
        [DataRow(true, false, DisplayName = "downgrade")]
        public void GrantingASecondCharacter_OnOtherTerms_UpdatesTheExistingRow(bool first, bool second)
        {
            Assert.IsTrue(Grant("Mainchar", first, out _, out _));

            Assert.IsTrue(Grant("Altchar", second, out var changed, out var reason), reason);

            Assert.IsTrue(changed);
            var row = backend.Grants.Single();
            Assert.AreEqual(MainCharacter, row.GranteeCharacterGuid);
            Assert.AreEqual("Mainchar", row.GranteeCharacterName);
            Assert.AreEqual(second, row.CanWithdraw);
            Assert.AreEqual(second ? VaultAccess.DepositWithdraw : VaultAccess.Deposit, AccessOf(Alt));
        }

        /// <summary>A downgrade must rewrite every row of the account, or the permissive one left behind keeps the right.</summary>
        [TestMethod]
        [DataRow(true, true, DisplayName = "both rows withdraw")]
        [DataRow(false, true, DisplayName = "second row withdraw")]
        [DataRow(true, false, DisplayName = "first row withdraw")]
        public void ADowngrade_RewritesEveryRowOfTheAccount(bool firstRow, bool secondRow)
        {
            Row("Mainchar", MainCharacter, firstRow);
            Row("Altchar", AltCharacter, secondRow);

            Assert.IsTrue(Grant("Mainchar", false, out var changed, out var reason), reason);

            Assert.IsTrue(changed);
            Assert.AreEqual(2, backend.Grants.Count);
            Assert.IsTrue(backend.Grants.All(g => !g.CanWithdraw));
            Assert.AreEqual(VaultAccess.Deposit, AccessOf(Main));
            Assert.AreEqual(VaultAccess.Deposit, AccessOf(Alt));
        }

        // ---------------------------------------------------------------- a failed write changes nothing

        [TestMethod]
        public void AFailedDowngrade_ChangesNothing_AndARetryBehavesLikeTheFirstAttempt()
        {
            Row("Mainchar", MainCharacter, true);
            Row("Altchar", AltCharacter, true);
            var listed = store.GetAccessListLines();
            backend.FailGrantWriteGuid = AltCharacter;   // the second row of the two

            Assert.IsFalse(Grant("Mainchar", false, out var changed, out var reason));

            Assert.IsFalse(changed);
            Assert.AreEqual(AccountVaultStore.UnavailableMessage, reason);
            Assert.IsTrue(backend.Grants.All(g => g.CanWithdraw));
            Assert.AreEqual(VaultAccess.DepositWithdraw, AccessOf(Alt));
            CollectionAssert.AreEqual(listed, store.GetAccessListLines());
            Assert.AreEqual(0, LogCount(AccountVaultAction.Grant));

            backend.FailGrantWriteGuid = 0;

            Assert.IsTrue(Grant("Mainchar", false, out changed, out reason), reason);
            Assert.IsTrue(changed);
            Assert.AreEqual(VaultAccess.Deposit, AccessOf(Alt));
            Assert.AreEqual(1, LogCount(AccountVaultAction.Grant));
        }

        [TestMethod]
        public void AFailedFirstGrant_ChangesNothing()
        {
            backend.FailGrantWriteGuid = MainCharacter;

            Assert.IsFalse(Grant("Mainchar", true, out var changed, out var reason));

            Assert.IsFalse(changed);
            Assert.AreEqual(AccountVaultStore.UnavailableMessage, reason);
            Assert.AreEqual(0, backend.Grants.Count);
            Assert.AreEqual(VaultAccess.None, AccessOf(Main));
            Assert.AreEqual(0, LogCount(AccountVaultAction.Grant));
        }

        /// <summary>
        /// The revoked name is a renamed character's stored one, which only its own row answers to: had that row
        /// alone been deleted, the retry would find nothing while the other row still gave the account access.
        /// </summary>
        [TestMethod]
        public void AFailedRevoke_ChangesNothing_AndARetryBehavesLikeTheFirstAttempt()
        {
            Row("Oldname", MainCharacter, true);
            Row("Altchar", AltCharacter, true);
            var listed = store.GetAccessListLines();
            backend.FailGrantWriteGuid = AltCharacter;

            Assert.IsFalse(Revoke("Oldname", out var canonical, out _, out var reason));

            Assert.IsNull(canonical);
            Assert.AreEqual(AccountVaultStore.UnavailableMessage, reason);
            Assert.AreEqual(2, backend.Grants.Count);
            Assert.AreEqual(VaultAccess.DepositWithdraw, AccessOf(Main));
            CollectionAssert.AreEqual(listed, store.GetAccessListLines());
            Assert.AreEqual(0, LogCount(AccountVaultAction.Revoke));

            backend.FailGrantWriteGuid = 0;

            Assert.IsTrue(Revoke("Oldname", out _, out var accountWide, out reason), reason);
            Assert.IsTrue(accountWide);
            Assert.AreEqual(0, backend.Grants.Count);
            Assert.AreEqual(2, LogCount(AccountVaultAction.Revoke));
        }

        /// <summary>
        /// The all-or-none half lives in the DAO, which needs a database to run: one SaveChanges after the loop, one
        /// ExecuteDelete for the whole list.
        /// </summary>
        [TestMethod]
        public void TheGrantWrites_AreOneStatementEach()
        {
            var dao = PooledLootSourceText.Read("Source/ACE.Database/ShardDatabase_AccountVault.cs");

            var upsert = PooledLootSourceText.MethodBody(dao, "public bool UpsertAccountVaultGrants(");
            Assert.AreEqual(1, Regex.Matches(upsert, @"SaveChanges\(").Count);

            var loop = PooledLootSourceText.MethodBody(upsert, "foreach (var row in rows)");
            Assert.IsFalse(loop.Contains("SaveChanges"), "one SaveChanges after the row loop, not inside it");

            var delete = PooledLootSourceText.MethodBody(dao, "public int DeleteAccountVaultGrants(");
            Assert.AreEqual(1, Regex.Matches(delete, @"ExecuteDelete\(").Count);
            Assert.IsFalse(delete.Contains("foreach"));
        }

        /// <summary>The row filter behind both writes translates on Pomelo.</summary>
        [TestMethod]
        public void TheGrantRowsQuery_Translates()
        {
            using var context = UnconnectedContext();

            var sql = ShardDatabase.AccountVaultGrantRowsQuery(context, OwnerAccount, new List<uint> { 11, 22 }).ToQueryString();

            StringAssert.Matches(sql, new Regex(@"`grantee_Character_Guid`\s+IN\s*\(", RegexOptions.IgnoreCase), sql);
            StringAssert.Matches(sql, new Regex(@"`owner_Account_Id`\s*=", RegexOptions.IgnoreCase), sql);
        }

        // ---------------------------------------------------------------- the /mule access lines

        [TestMethod]
        public void TheAccessList_MarksADeletedCharactersRow_AndOnlyThat()
        {
            Row("Mainchar", MainCharacter, true);
            Row("Gonechar", 0x56000099, false);
            Row("Stranger", StrangerCharacter, false);
            Character("Stranger", StrangerCharacter, 0);   // still exists (pending deletion counts), account not loaded

            CollectionAssert.AreEquivalent(new[]
            {
                "  Mainchar (deposit and withdraw)",
                "  Gonechar (deposit only) (character no longer exists, gives no access)",
                "  Stranger (deposit only)",
            }, store.GetAccessListLines());

            backend.FailGrantRead = true;
            Assert.IsNull(store.GetAccessListLines(), "a failed read is never an empty list");
        }

        /// <summary>With the list unread, a write could add a second row beside one that already covers the account.</summary>
        [TestMethod]
        public void Grant_OnAFailedRead_IsRefused_AndWritesNothing()
        {
            Row("Mainchar", MainCharacter, true);
            backend.FailGrantRead = true;

            Assert.IsFalse(Grant("Altchar", false, out var changed, out var reason));

            Assert.IsFalse(changed);
            Assert.AreEqual(AccountVaultStore.UnavailableMessage, reason);
            Assert.AreEqual(0, backend.UpsertGrantCalls);
            Assert.AreEqual(1, backend.Grants.Count);
        }

        // ---------------------------------------------------------------- 4: legacy duplicate rows

        [TestMethod]
        [DataRow(true, false, DisplayName = "withdraw row first")]
        [DataRow(false, true, DisplayName = "withdraw row second")]
        public void TwoRowsForOneAccount_TheMorePermissiveWins_AndIsListedOnce(bool firstRow, bool secondRow)
        {
            Row("Mainchar", MainCharacter, firstRow);
            Row("Altchar", AltCharacter, secondRow);

            Assert.AreEqual(VaultAccess.DepositWithdraw, AccessOf(Main), "even the character named by the deposit-only row");
            Assert.AreEqual(VaultAccess.DepositWithdraw, AccessOf(Alt));

            var listed = store.GetGrantsByAccount();
            Assert.AreEqual(1, listed.Count);
            Assert.IsTrue(listed[0].CanWithdraw);
        }

        [TestMethod]
        public void TheGrantList_KeepsAccountsApart_AndEveryUnresolvedRow()
        {
            Row("Mainchar", MainCharacter, true);
            Row("Stranger", StrangerCharacter, false);
            Row("Gonechar", 0x56000098, false);
            Row("Gonetwo", 0x56000099, false);

            CollectionAssert.AreEqual(new[] { "Gonechar", "Gonetwo", "Mainchar", "Stranger" },
                store.GetGrantsByAccount().Select(g => g.GranteeCharacterName).OrderBy(n => n).ToArray());

            backend.FailGrantRead = true;
            Assert.IsNull(store.GetGrantsByAccount(), "a failed read is never an empty list");
        }

        // ---------------------------------------------------------------- 5: fail closed

        [TestMethod]
        public void ADeletedGrantee_LeavesOnlyTheExactCharacterMatch()
        {
            Row("Mainchar", MainCharacter, true);
            world.Characters.Remove("Mainchar");

            Assert.AreEqual(VaultAccess.None, AccessOf(Alt));
            Assert.AreEqual(VaultAccess.DepositWithdraw, AccessOf(Main));
        }

        [TestMethod]
        public void AnUnreadableGranteeAccount_MatchesNoOtherCharacter_AndNotAnUnresolvedActor()
        {
            Row("Mainchar", MainCharacter, true);
            Character("Mainchar", MainCharacter, 0);

            Assert.AreEqual(VaultAccess.None, AccessOf(Alt));
            Assert.AreEqual(VaultAccess.None, AccessOf(new VaultActor(0, AltCharacter, "Altchar")), "account id 0 never matches account id 0");
            Assert.AreEqual(VaultAccess.DepositWithdraw, AccessOf(Main));
        }

        [TestMethod]
        public void AFailedGrantRead_IsARefusal_ForAnAlt()
        {
            Row("Mainchar", MainCharacter, true);
            backend.FailGrantRead = true;

            Assert.IsFalse(store.TryGetAccess(Alt, out var access, out var reason));

            Assert.AreEqual(VaultAccess.None, access);
            Assert.AreEqual(AccountVaultStore.UnavailableMessage, reason);
        }

        [TestMethod]
        public void TheRule_NeverMatchesAccountZeroOrGuidZero()
        {
            var row = new AccountVaultGrant { GranteeCharacterGuid = MainCharacter, CanWithdraw = true };

            Assert.IsFalse(VaultGrantRules.AppliesTo(row, AltCharacter, 0, _ => 0));
            Assert.IsFalse(VaultGrantRules.AppliesTo(row, AltCharacter, GranteeAccount, _ => 0));
            Assert.IsFalse(VaultGrantRules.AppliesTo(new AccountVaultGrant(), 0, 0, _ => 0));
            Assert.IsFalse(VaultGrantRules.AppliesTo(null, AltCharacter, GranteeAccount, _ => GranteeAccount));
            Assert.IsTrue(VaultGrantRules.AppliesTo(row, AltCharacter, GranteeAccount, _ => GranteeAccount));
        }

        // ---------------------------------------------------------------- 6: own account

        [TestMethod]
        public void GrantingYourOwnAlt_IsRefused()
        {
            Assert.IsFalse(Grant("Vaultalt", true, out _, out var reason));

            StringAssert.Contains(reason, "your own account");
            Assert.AreEqual(0, backend.Grants.Count);
        }

        // ---------------------------------------------------------------- 7: shared-with-me reads

        [TestMethod]
        public void TheGranteeKeyedRead_AsksForEveryCharacterOnTheAccount()
        {
            Row("Mainchar", MainCharacter, true);
            Row("Stranger", StrangerCharacter, true);

            var guids = VaultGrantRules.GranteeGuids(GranteeAccount, AltCharacter,
                account => world.Characters.Values.Where(c => c.accountId == account).Select(c => c.guid));

            CollectionAssert.AreEquivalent(new[] { MainCharacter, AltCharacter }, guids);
            CollectionAssert.AreEqual(new[] { MainCharacter },
                backend.GetAccountVaultGrantsForGrantees(guids).Select(g => g.GranteeCharacterGuid).ToArray());
        }

        [TestMethod]
        public void TheGranteeKeyedRead_WithAnUnresolvedAccount_AsksForTheCharacterAlone()
        {
            var guids = VaultGrantRules.GranteeGuids(0, AltCharacter, _ => new[] { MainCharacter });

            CollectionAssert.AreEqual(new[] { AltCharacter }, guids);
        }

        [TestMethod]
        public void SharedMules_AreListedOncePerOwner_WithTheWithdrawRowFirst()
        {
            var rows = new[]
            {
                new AccountVaultGrant { Id = 1, OwnerAccountId = 8, CanWithdraw = false },
                new AccountVaultGrant { Id = 2, OwnerAccountId = 8, CanWithdraw = true },
                new AccountVaultGrant { Id = 4, OwnerAccountId = 7, CanWithdraw = false },
                new AccountVaultGrant { Id = 3, OwnerAccountId = 7, CanWithdraw = false },
            };

            CollectionAssert.AreEqual(new uint[] { 3, 2 }, VaultGrantRules.OnePerOwner(rows).Select(g => g.Id).ToArray());
        }

        private static ShardDbContext UnconnectedContext() => new ShardDbContext(new DbContextOptionsBuilder<ShardDbContext>()
            .UseMySql("server=127.0.0.1;port=3306;user=none;password=none;database=none",
                new MySqlServerVersion(new Version(8, 0, 36)))
            .Options);

        /// <summary>The production IN query translates on Pomelo (an array's Contains would not).</summary>
        [TestMethod]
        public void TheGranteeKeyedQuery_Translates()
        {
            using var context = UnconnectedContext();

            var sql = ShardDatabase.AccountVaultGrantsForGranteesQuery(context, new List<uint> { 11, 22 }).ToQueryString();

            StringAssert.Matches(sql, new Regex(@"`grantee_Character_Guid`\s+IN\s*\(", RegexOptions.IgnoreCase), sql);
        }

        // ---------------------------------------------------------------- player-facing text and wiring

        [TestMethod]
        public void TheTexts_SayTheAccessCoversTheAccount()
        {
            Assert.AreEqual("Every character on Frampt's account can now see, deposit to and withdraw from your vault.",
                VaultShareText.GrantConfirmation("Frampt", true));
            Assert.AreEqual("Every character on Frampt's account can now see and deposit to your vault. They cannot take anything out.",
                VaultShareText.GrantConfirmation("Frampt", false));
            Assert.AreEqual("Ayan has shared their vault with your account - use /mule Ayan to open it. Every character on your account may deposit and withdraw.",
                VaultShareText.GrantNotice("Ayan", "/mule Ayan", true));
            Assert.AreEqual("Ayan has shared their vault with your account - use /mule Ayan to open it. Every character on your account may deposit, but not withdraw.",
                VaultShareText.GrantNotice("Ayan", "/mule Ayan", false));
            Assert.AreEqual("No character on Frampt's account can see your vault now.", VaultShareText.RevokeConfirmation("Frampt", true));
            Assert.AreEqual("Frampt no longer has access to your vault.", VaultShareText.RevokeConfirmation("Frampt", false));
            StringAssert.Contains(VaultShareText.AccessHeader, "every character on that account");
            StringAssert.Contains(MuleCommandParser.HelpText, "share with every character on <name>'s account");
            StringAssert.Contains(MuleCommandParser.HelpText, "remove access for every character on <name>'s account");
        }

        /// <summary>
        /// The Player and PlayerManager halves cannot run in this harness, so their wiring is pinned: the search and
        /// list read by account, the notice goes to the account's online characters, and the account lookup is the
        /// in-memory roster.
        /// </summary>
        [TestMethod]
        public void TheLiveWiring_IsAccountWide_AndTheAccountLookupReadsNoDatabase()
        {
            var search = PooledLootSourceText.Read("Source/ACE.Server/WorldObjects/Player_Mule_Search.cs");
            StringAssert.Matches(search, new Regex(@"GetGrantsForGrantee\(ownAccountId,\s*Guid\.Full\)"));

            var vendor = PooledLootSourceText.Read("Source/ACE.Server/WorldObjects/Player_Mule_Vendor.cs");
            StringAssert.Matches(vendor, new Regex(@"store\.GetAccessListLines\(\)"));
            StringAssert.Matches(vendor, new Regex(@"foreach \(var grantee in OnlineCharactersSharingAccount\(canonicalName\)\)"));
            StringAssert.Matches(vendor, new Regex(@"GetAccountPlayersSnapshot\(accountId\)\.OfType<Player>\(\)"));

            var worldSource = PooledLootSourceText.Read("Source/ACE.Server/Entity/AccountVault/IAccountVaultWorldSource.cs");
            StringAssert.Matches(worldSource, new Regex(@"CharacterExists\(uint characterGuid\)\s*\{\s*return PlayerManager\.FindByGuid\(characterGuid\) != null;\s*\}"));

            var manager = PooledLootSourceText.Read("Source/ACE.Server/Managers/AccountVaultManager.cs");
            StringAssert.Matches(manager, new Regex(@"ResolveCharacterAccountId\(uint characterGuid\)\s*\{\s*return PlayerManager\.FindByGuid\(characterGuid\)\?\.Account\?\.AccountId \?\? 0;\s*\}"));
            StringAssert.Matches(manager, new Regex(@"GetAccountPlayersSnapshot\(id\)\.Select\(p => p\.Guid\.Full\)\);\s*return shardBackend\.GetAccountVaultGrantsForGrantees\(guids\);"));
        }
    }
}
