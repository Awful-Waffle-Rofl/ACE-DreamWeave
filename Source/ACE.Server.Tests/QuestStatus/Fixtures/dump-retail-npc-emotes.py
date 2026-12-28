#!/usr/bin/env python3
# Dumps the real ace_world emote rows of the named NPCs into the TSV fixture for QuestStatusRetailNpcTests.
# Read-only: needs the ace_ro account (credentials in ~/.my.cnf). Usage:
#   python3 -I dump-retail-npc-emotes.py retail-npc-emotes.tsv [<wcid,wcid,...>]
# With no wcid list it dumps DEFAULT_WCIDS, the list the committed fixture was built from.
import subprocess, sys

DEFAULT_WCIDS = [
    # labelled-sample mismatches and rule cases
    73051, 11200, 38738, 28312, 37042, 53206, 53208, 27265, 46017,
    # the 15 sampled correct greens
    34820, 88434, 11372, 9495, 23336, 40461, 28683, 31284, 26457, 34746, 34914, 37065, 30994, 25790,
    # review of #2436: flags the NPC stamps but never erases (A2 must not gate on them)
    72262, 72263, 38034,
    # owner's general rule (2026-12-01): Tanada Han-Tu, Blue Lever, Eye of the Watcher, Holtburg guide Rufina,
    # Marcus Manfried, Run Warden of Enlightenment, Frest Greelving
    87704, 52071, 27941, 44890, 40996, 32443, 22088,
]

OUT = sys.argv[1]
WCIDS = [int(x) for x in sys.argv[2].split(',')] if len(sys.argv) > 2 else DEFAULT_WCIDS

# Display-only emote types whose Message the evaluator never reads (safe to shorten).
DISPLAY = {1, 8, 10, 13, 16, 17, 18, 25, 26, 64, 65, 68}
# Types whose Message is a quest name (player or NPC registry), for the quest-row export.
QUESTISH = {20, 21, 22, 30, 31, 32, 33, 70, 102, 103, 106, 107}

def q(sql):
    r = subprocess.run(['mysql', '-u', 'ace_ro', '-h', '127.0.0.1', 'ace_world', '-N', '--batch', '--raw', '-e', sql],
                       capture_output=True, text=True, check=True)
    rows = []
    for line in r.stdout.split('\n'):
        if line == '':
            continue
        rows.append(line.split('\t'))
    return rows

def clean(col):
    return f"ifnull(replace(replace(replace({col}, char(9), ' '), char(10), ' '), char(13), ' '), '~')"

def n(col):
    return f"ifnull({col}, '~')"

ids = ','.join(str(w) for w in WCIDS)

names = {int(r[0]): r[1] for r in q(f"select class_Id, {clean('class_Name')} from weenie where class_Id in ({ids})")}
allow = {int(r[0]): r[1] for r in q(f"select object_Id, value+0 from weenie_properties_bool where type=8 and object_Id in ({ids})")}
sets = q(f"select object_Id, id, category, probability, {n('weenie_Class_Id')}, {clean('quest')} from weenie_properties_emote where object_Id in ({ids}) order by object_Id, id")
acts = q(f"select a.emote_Id, a.`order`, a.type, {clean('a.message')}, {clean('a.test_String')}, {n('a.min')}, {n('a.max')}, {n('a.min_64')}, {n('a.max_64')}, {n('a.min_Dbl')}, {n('a.max_Dbl')}, {n('a.stat')}, {n('a.amount')}, {n('a.amount_64')}, {n('a.weenie_Class_Id')}, {n('a.stack_Size')} "
         f"from weenie_properties_emote_action a join weenie_properties_emote e on e.id=a.emote_Id where e.object_Id in ({ids}) order by e.object_Id, a.emote_Id, a.`order`")

quests = set()
for s in sets:
    if s[5] != '~':
        quests.add(s[5].split('@')[0])
for a in acts:
    t = int(a[2])
    if t in QUESTISH and a[3] != '~':
        quests.add(a[3].split('@')[0])
    if t in DISPLAY and a[3] != '~' and len(a[3]) > 40:
        a[3] = a[3][:40].rstrip()

qrows = []
if quests:
    inlist = ','.join("'" + x.replace("'", "''") + "'" for x in sorted(quests))
    qrows = q(f"select name, min_Delta, max_Solves from quest where name in ({inlist}) order by name")

missing = [w for w in WCIDS if w not in names]
if missing:
    sys.exit(f'missing weenies: {missing}')

with open(OUT, 'w', newline='\n') as f:
    f.write('# Real ace_world emote rows for QuestStatusRetailNpcTests, read with the read-only account on 2026-12-01.\n')
    f.write('# Regenerate with dump-retail-npc-emotes.py (same folder); do not hand-edit. ~ is NULL.\n')
    f.write('# Display-only messages (Tell, DirectBroadcast and similar) are cut to 40 characters; the evaluator never reads them.\n')
    f.write('# N wcid allowGive name | S wcid emoteId category probability setWcid quest | A emoteId order type message testString min max min64 max64 minDbl maxDbl stat amount amount64 wcid stackSize | Q name minDelta maxSolves\n')
    for w in WCIDS:
        f.write('\t'.join(['N', str(w), allow.get(w, '0'), names[w]]) + '\n')
    for s in sets:
        f.write('\t'.join(['S'] + s) + '\n')
    for a in acts:
        f.write('\t'.join(['A'] + a) + '\n')
    for r in qrows:
        f.write('\t'.join(['Q'] + r) + '\n')

print(f'npcs={len(WCIDS)} sets={len(sets)} actions={len(acts)} quests={len(qrows)} of {len(quests)} named')
