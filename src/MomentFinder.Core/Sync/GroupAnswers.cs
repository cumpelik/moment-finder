using System.Globalization;
using Dapper;
using MomentFinder.Analysis;
using MomentFinder.Data;
using MomentFinder.Library;

namespace MomentFinder.Sync;

/// <summary>
/// Once (December 2026): naming a group of Who is this used to confirm every face of the group, while the user saw
/// one. Groups of faces from videos (helmets and goggles on a ski day look alike) held several people, so two
/// others were confirmed as the one named, both in one moment of one video. Such answers given on this computer are taken
/// back, all but the face the user saw (the clearest of the group, with its track); the matching then names the rest
/// again with its guards, or asks. Taken back means the word is withdrawn (no value), not "no": the same person may
/// still be found there. The other computers follow by the facts (FactApplier.PeopleOf).
/// </summary>
public static class GroupAnswers
{
    private const string Done = "group_answers_undone";

    /// <summary>One answer of a group: its words came within this of each other (a review page is one click too, but asks about a few).</summary>
    private const long SameAnswerMs = 1500;

    /// <summary>A group of faces from this many videos at once: a review page shows them as tiles the user saw, but says "no" to some too.</summary>
    private const int Videos = 3;

    public static void UndoOnce(Database db)
    {
        if (db.GetSetting(Done) == "1") return;
        var device = db.Device.Id;
        using var c = db.Open();
        using var tx = c.BeginTransaction();
        var mine = "%." + device;
        var yes = c.Query<(string Obj, string Person, string Hlc)>(
            "SELECT obj, field, hlc FROM fact WHERE obj LIKE 'd:%' AND value=@yes AND hlc LIKE @mine",
            new { yes = PersonFacts.Yes, mine }, tx).Select(f => (f.Obj, f.Person, Ms: Ms(f.Hlc))).Where(f => f.Ms > 0).OrderBy(f => f.Ms).ToList();
        var no = c.Query<(string Person, string Hlc)>(
            "SELECT field, hlc FROM fact WHERE obj LIKE 'd:%' AND value=@no AND hlc LIKE @mine",
            new { no = PersonFacts.No, mine }, tx).Select(f => (f.Person, Ms: Ms(f.Hlc))).ToList();
        var videos = c.Query<string>("SELECT uid FROM media WHERE kind=@video AND uid IS NOT NULL", new { video = (int)MediaKind.Video }, tx).ToHashSet();

        var answers = new List<List<(string Obj, string Person, long Ms)>>();
        foreach (var f in yes)
        {
            if (answers.Count > 0 && answers[^1][^1] is var last && last.Person == f.Person && f.Ms - last.Ms < SameAnswerMs) answers[^1].Add(f);
            else answers.Add([f]);
        }
        var undone = 0;
        foreach (var answer in answers)
        {
            var person = answer[0].Person;
            var media = answer.Select(f => Keys.ParseDetection(f.Obj)?.MediaUid).OfType<string>().ToHashSet();
            if (media.Count(videos.Contains) < Videos) continue;
            if (no.Any(n => n.Person == person && Math.Abs(n.Ms - answer[0].Ms) < 5000)) continue;
            var personId = c.ExecuteScalar<long?>("SELECT id FROM person WHERE uid=@person", new { person }, tx);

            // The detections of the answer here, and the face the user saw: the clearest one, with its track and body.
            var ids = new Dictionary<string, (long Id, int Kind, double Quality)>();
            foreach (var uid in media)
            {
                var rows = c.Query<(long Id, int Kind, double Quality)>(
                    "SELECT d.id, d.kind, d.quality FROM detection d JOIN media m ON m.id=d.media_id WHERE m.uid=@uid", new { uid }, tx).ToDictionary(r => r.Id);
                foreach (var (id, key) in PersonFacts.DetectionKeys(c, tx, rows.Keys)) ids[key] = rows[id];
            }
            var found = answer.Where(f => ids.ContainsKey(f.Obj)).Select(f => ids[f.Obj]).ToList();
            var kept = new HashSet<long>();
            if (found.Count > 0)
            {
                var seen = found.OrderByDescending(d => d.Kind == (int)DetectionKind.Face).ThenByDescending(d => d.Quality).First();
                // As PeopleRepository.SamePersonDetectionIds, inside this transaction.
                kept = c.Query<long>("""
                    WITH d AS (SELECT id, track, linked_id FROM detection WHERE id=@Id),
                         t AS (SELECT x.id FROM detection x, d WHERE x.id=d.id OR (d.track IS NOT NULL AND x.track=d.track))
                    SELECT id FROM t
                    UNION SELECT f.id FROM detection f WHERE f.linked_id IN (SELECT id FROM t)
                    UNION SELECT linked_id FROM detection WHERE id IN (SELECT id FROM t) AND linked_id IS NOT NULL
                    """, new { seen.Id }, tx).ToHashSet();
            }
            foreach (var f in answer)
            {
                if (ids.TryGetValue(f.Obj, out var d) && kept.Contains(d.Id)) continue;
                db.Facts.Set(c, tx, f.Obj, person, null);
                if (d.Id != 0 && personId != null)
                    c.Execute("UPDATE detection SET person_id=NULL, assign_source=NULL, confidence=NULL, confirmed=0 WHERE id=@Id AND person_id=@personId AND confirmed=1",
                        new { d.Id, personId }, tx);
                undone++;
            }
        }
        c.Execute("INSERT INTO setting(key,value) VALUES(@Done,'1') ON CONFLICT(key) DO UPDATE SET value=excluded.value", new { Done }, tx);
        tx.Commit();
        if (undone > 0) Console.Error.WriteLine($"Group answers: {undone} faces and figures nobody saw are no longer confirmed");
    }

    private static long Ms(string hlc) =>
        long.TryParse(hlc.Split('.')[0], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var ms) ? ms : 0;
}
