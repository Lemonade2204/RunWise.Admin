using QuestPDF.Fluent;
using QuestPDF.Helpers;
using QuestPDF.Infrastructure;

namespace RunWise.Admin.Services;

// Builds the "Download PDF" statistics report: the Dashboard and Insights numbers in one file.
// Totals only: no names, emails or single runs, so the file is safe to pass around.
public sealed class StatsReport(SupabaseAdminClient supabase, AdminClock clock)
{
    private const string Blue = "#4A6CF7";
    private const string Track = "#E6E9F2";
    private const string Muted = "#6B7280";

    private static readonly (RunSource Source, string Label, string Color)[] Sources =
    {
        (RunSource.RunWise, "RunWise (phone GPS)", "#4A6CF7"),
        (RunSource.WatchRun, "Watch runs", "#16A34A"),
        (RunSource.WatchWalk, "Watch walks", "#E0A100"),
    };

    // Same keys and names as the Insights page
    private static readonly (string Key, string Label)[] AllergenNames =
    {
        ("peanuts", "Peanuts"), ("tree_nuts", "Tree nuts"), ("milk", "Milk / dairy"), ("eggs", "Eggs"),
        ("fish", "Fish"), ("shellfish", "Shellfish"), ("soy", "Soy"), ("wheat", "Wheat / gluten"),
        ("sesame", "Sesame"), ("pork", "No pork (diet)"),
    };

    public string FileName() => $"RunWise-statistics-{clock.Today:yyyy-MM-dd}.pdf";

    public async Task<byte[]> BuildAsync()
    {
        var schema = await supabase.GetSchemaStatusAsync();
        var users = await supabase.GetUsersAsync();
        var runs = await supabase.GetRunsAsync(since: null);
        var profiles = await supabase.GetProfilesAsync(withDietary: schema.ProfileDietary);
        var hrGraphs = schema.RunHeartRateSeries ? await supabase.CountRunsWithHeartRateGraphAsync() : null;

        return Render(users, runs, profiles, schema, hrGraphs);
    }

    private byte[] Render(List<UserRow> users, List<RunRow> runs, List<ProfileRow> profiles, SchemaStatus schema, int? hrGraphs)
    {
        // ---------- Numbers (same rules as the Dashboard and Insights pages) ----------
        DateTime Since(int days) => clock.ToUtc(clock.Today.AddDays(-(days - 1)));
        List<RunRow> Recent(int days) => runs.Where(r => r.StartedAt >= Since(days)).ToList();
        static double AvgKm(List<RunRow> list) => list.Count > 0 ? list.Average(r => r.DistanceKm) : 0;

        var last7 = Recent(7);
        var last30Utc = DateTime.UtcNow.AddDays(-30);

        var perDayCounts = runs.GroupBy(r => clock.ToLocal(r.StartedAt).Date).ToDictionary(g => g.Key, g => g.Count());
        var perDay = Enumerable.Range(0, 14).Select(i => clock.Today.AddDays(i - 13))
                               .Select(d => (Day: d, Count: perDayCounts.GetValueOrDefault(d))).ToList();
        var weekly = AdminStats.Weekly(runs, clock, 12);
        var retention = new[] { AdminStats.Retention(users, runs, 7), AdminStats.Retention(users, runs, 30) };
        var heartRate = new[]
        {
            ("Last 30 days", AdminStats.HeartRateShare(Recent(30))),
            ("All time", AdminStats.HeartRateShare(runs)),
        };
        var peak = AdminStats.PeakGrid(runs, clock);
        var peakMax = peak.Cast<int>().DefaultIfEmpty(0).Max();
        var busiest = AdminStats.Busiest(peak);

        var profileById = profiles.ToDictionary(p => p.Id);
        var runners = runs.Select(r => r.UserId).ToHashSet();
        var recentRunners = runs.Where(r => r.StartedAt >= last30Utc).Select(r => r.UserId).ToHashSet();
        bool HasBasics(UserRow u) => profileById.TryGetValue(u.Id, out var p) && p.HasBasics;

        var funnel = new (string Label, int Count)[]
        {
            ("Signed up", users.Count),
            ("Confirmed email", users.Count(u => u.EmailConfirmed)),
            ("Finished profile setup", users.Count(HasBasics)),
            ("Logged a first run", users.Count(u => runners.Contains(u.Id))),
            ("Ran in the last 30 days", users.Count(u => recentRunners.Contains(u.Id))),
        };
        var attention = new (int Count, string Text)[]
        {
            (users.Count(u => !u.EmailConfirmed && u.CreatedAt <= DateTime.UtcNow.AddDays(-3)),
                "accounts never confirmed their email (3+ days old)"),
            (users.Count(u => u.EmailConfirmed && !HasBasics(u)),
                "confirmed users haven't finished profile setup"),
            (users.Count(u => u.CreatedAt <= DateTime.UtcNow.AddDays(-7) && !runners.Contains(u.Id)),
                "users signed up a week or more ago and never logged a run"),
            (runs.Count(r => r.LooksWrong),
                "runs look like GPS errors (over 100 km, or faster than 25 km/h)"),
        };

        var ageGroups = new (string, int)[]
        {
            ("Under 18", profiles.Count(p => p.Age < 18)),
            ("18–24", profiles.Count(p => p.Age is >= 18 and <= 24)),
            ("25–34", profiles.Count(p => p.Age is >= 25 and <= 34)),
            ("35–44", profiles.Count(p => p.Age is >= 35 and <= 44)),
            ("45–54", profiles.Count(p => p.Age is >= 45 and <= 54)),
            ("55+", profiles.Count(p => p.Age >= 55)),
            ("Not set", profiles.Count(p => !p.Age.HasValue)),
        };
        var genders = new (string, int)[]
        {
            ("Male", profiles.Count(p => p.Gender == "male")),
            ("Female", profiles.Count(p => p.Gender == "female")),
            ("Other", profiles.Count(p => p.Gender == "other")),
            ("Prefer not to say", profiles.Count(p => p.Gender == "prefer_not_to_say")),
            ("Not set", profiles.Count(p => string.IsNullOrEmpty(p.Gender))),
        };
        var withDiet = profiles.Count(p => p.Allergies.Count > 0 || p.HasFoodsToAvoid);
        var allergens = AllergenNames
            .Select(a => (a.Label, profiles.Count(p => p.Allergies.Contains(a.Key))))
            .Append(("Other foods (own list)", profiles.Count(p => p.HasFoodsToAvoid)))
            .OrderByDescending(a => a.Item2)
            .ToList();
        var sourcePeriods = new[]
        {
            ("Last 30 days", runs.Where(r => r.StartedAt >= last30Utc).ToList()),
            ("All time", runs),
        };

        // ---------- Layout ----------
        return Document.Create(doc => doc.Page(page =>
        {
            page.Size(PageSizes.A4);
            page.Margin(36);
            page.DefaultTextStyle(t => t.FontSize(10).FontColor("#1F2937"));

            page.Header().PaddingBottom(14).Row(row =>
            {
                row.RelativeItem().Column(c =>
                {
                    c.Item().Text("RunWise statistics").FontSize(20).Bold().FontColor(Blue);
                    c.Item().Text($"Generated {clock.Now:MMMM d, yyyy · h:mm tt} ({clock.ZoneName})").FontSize(9).FontColor(Muted);
                });
                row.ConstantItem(140).AlignRight().AlignBottom().Text("Totals only · no personal data").FontSize(8).FontColor(Muted);
            });

            page.Footer().AlignCenter().Text(t =>
            {
                t.DefaultTextStyle(s => s.FontSize(8).FontColor(Muted));
                t.Span("Page ");
                t.CurrentPageNumber();
                t.Span(" of ");
                t.TotalPages();
            });

            page.Content().Column(col =>
            {
                col.Spacing(16);

                // Overview tiles
                col.Item().Element(Section("Overview")).Table(t =>
                {
                    t.ColumnsDefinition(c => { for (int i = 0; i < 5; i++) c.RelativeColumn(); });
                    Tile(t, "Users", users.Count.ToString("N0"), $"+{users.Count(u => u.CreatedAt >= Since(7))} in the last 7 days");
                    Tile(t, "Active runners", last7.Select(r => r.UserId).Distinct().Count().ToString("N0"), "ran in the last 7 days");
                    Tile(t, "Runs", runs.Count.ToString("N0"), $"{last7.Count} in the last 7 days");
                    Tile(t, "Distance", $"{runs.Sum(r => r.DistanceKm):N0} km", $"{last7.Sum(r => r.DistanceKm):N1} km in the last 7 days");
                    Tile(t, "Avg distance", $"{AvgKm(runs):N1} km", $"{AvgKm(Recent(28)):N1} km in the last 4 weeks");
                });

                // Runs per week
                col.Item().Element(Section("Runs and distance per week · last 12 weeks")).Table(t =>
                {
                    t.ColumnsDefinition(c => { c.ConstantColumn(80); c.ConstantColumn(45); c.ConstantColumn(60); c.RelativeColumn(); });
                    HeaderRow(t, "Week of", "Runs", "km", "");
                    var max = weekly.Max(w => w.Runs);
                    foreach (var w in weekly)
                    {
                        Cell(t).Text(w.WeekStart.ToString("MMM d"));
                        Cell(t).AlignRight().Text(w.Runs.ToString("N0"));
                        Cell(t).AlignRight().Text(w.Km.ToString("N1"));
                        Cell(t).PaddingLeft(10).AlignMiddle().Element(c => Bar(c, w.Runs, max));
                    }
                });

                // Runs per day
                col.Item().Element(Section("Runs per day · last 14 days")).Table(t =>
                {
                    t.ColumnsDefinition(c => { c.ConstantColumn(80); c.ConstantColumn(45); c.RelativeColumn(); });
                    HeaderRow(t, "Day", "Runs", "");
                    var max = perDay.Max(p => p.Count);
                    foreach (var (day, count) in perDay)
                    {
                        Cell(t).Text(day.ToString("ddd, MMM d"));
                        Cell(t).AlignRight().Text(count.ToString("N0"));
                        Cell(t).PaddingLeft(10).AlignMiddle().Element(c => Bar(c, count, max));
                    }
                });

                // Retention + heart rate
                col.Item().ShowEntire().Row(row =>
                {
                    row.Spacing(20);
                    row.RelativeItem().Element(Section("Retention")).Column(c =>
                    {
                        c.Item().PaddingBottom(4).Text("Users still running 7 and 30 days after signing up.").FontSize(8).FontColor(Muted);
                        foreach (var r in retention)
                            Meter(c, $"After {r.Days} days", r.Retained, r.Eligible,
                                $"{(r.Eligible > 0 ? r.Share.ToString("P0") : "–")} ({r.Retained} of {r.Eligible})");
                    });
                    row.RelativeItem().Element(Section("Health Connect / watch usage")).Column(c =>
                    {
                        c.Item().PaddingBottom(4).Text("Share of runs that recorded heart rate.").FontSize(8).FontColor(Muted);
                        foreach (var (label, (with, total)) in heartRate)
                            Meter(c, label, with, total, $"{Share(with, total)} ({with} of {total} runs)");
                        c.Item().PaddingTop(2).Text(
                            $"Users with a heart-rate run: {runs.Where(r => r.HasHeartRate).Select(r => r.UserId).Distinct().Count()} of {runners.Count} runners")
                            .FontSize(8).FontColor(Muted);
                    });
                });

                // Peak running times heatmap
                col.Item().Element(Section("Peak running times · all runs")).Column(c =>
                {
                    if (busiest is var (busyDay, busyHour))
                        c.Item().PaddingBottom(6).Text($"Busiest day: {busyDay} · busiest hour: {busyHour}").Bold();
                    c.Item().Table(t =>
                    {
                        t.ColumnsDefinition(cd => { cd.ConstantColumn(30); for (int h = 0; h < 24; h++) cd.RelativeColumn(); });
                        t.Cell();
                        // One label per 3 hours, starting at the left edge of its hour
                        for (int h = 0; h < 24; h += 3)
                            t.Cell().ColumnSpan(3).PaddingLeft(1).Text(AdminStats.HourName(h).Replace(" ", "")).FontSize(6).FontColor(Muted);
                        for (int d = 0; d < 7; d++)
                        {
                            t.Cell().AlignMiddle().Text(AdminStats.DayName(d)[..3]).FontSize(8);
                            for (int h = 0; h < 24; h++)
                                t.Cell().Padding(1).Height(12).Background(HeatColor(peak[d, h], peakMax));
                        }
                    });
                    c.Item().PaddingTop(4).Text("Darker = more runs started in that hour (Philippine time).").FontSize(8).FontColor(Muted);
                });

                // Getting started funnel
                col.Item().Element(Section("Getting started")).Column(c =>
                {
                    c.Item().PaddingBottom(4).Text("Where new users drop off, as a share of everyone who signed up.").FontSize(8).FontColor(Muted);
                    foreach (var (label, count) in funnel)
                        Meter(c, label, count, users.Count, $"{count} ({Share(count, users.Count)})");
                });

                // Needs attention
                col.Item().Element(Section("Needs attention")).Table(t =>
                {
                    t.ColumnsDefinition(c => { c.ConstantColumn(45); c.RelativeColumn(); });
                    foreach (var (count, text) in attention)
                    {
                        Cell(t).AlignRight().PaddingRight(10).Text(count.ToString("N0")).Bold().FontColor(count > 0 ? "#B45309" : Muted);
                        Cell(t).Text(text);
                    }
                });

                // Who uses RunWise
                col.Item().Element(Section("Who uses RunWise")).Column(c =>
                {
                    c.Item().PaddingBottom(4).Text(
                        $"From profile setup: {profiles.Count(p => p.Age.HasValue)} of {profiles.Count} profiles have a birthday, " +
                        $"{profiles.Count(p => !string.IsNullOrEmpty(p.Gender))} a gender.").FontSize(8).FontColor(Muted);
                    c.Item().Row(row =>
                    {
                        row.Spacing(20);
                        row.RelativeItem().Column(a => CountList(a, "Age", ageGroups));
                        row.RelativeItem().Column(g => CountList(g, "Gender", genders));
                    });
                });

                // Run sources
                col.Item().Element(Section("Where runs come from")).Column(sc =>
                {
                sc.Item().Table(t =>
                {
                    t.ColumnsDefinition(c => { c.RelativeColumn(2); foreach (var _ in Sources) c.RelativeColumn(); c.RelativeColumn(); });
                    HeaderRow(t, new[] { "" }.Concat(Sources.Select(s => s.Label)).Append("Total").ToArray());
                    foreach (var (label, list) in sourcePeriods)
                    {
                        Cell(t).Text(label).Bold();
                        foreach (var s in Sources)
                        {
                            var n = list.Count(r => r.Source == s.Source);
                            Cell(t).AlignRight().Text($"{n:N0} ({Share(n, list.Count)})");
                        }
                        Cell(t).AlignRight().Text(list.Count.ToString("N0"));
                    }
                });
                sc.Item().PaddingTop(4).Text(
                    "Heart rate graphs saved with runs: " +
                    (hrGraphs is int g ? $"{g:N0} of {runs.Count(r => r.HasHeartRate):N0} runs with heart rate" : "– (needs the heart rate migration)"))
                    .FontSize(8).FontColor(Muted);
                });

                // Food allergies
                col.Item().Element(Section("Food allergies and foods avoided")).Column(c =>
                {
                    if (!schema.ProfileDietary)
                        c.Item().Text("Shown once the food allergy migration has been run.").FontColor(Muted);
                    else if (withDiet == 0)
                        c.Item().Text("No one has set food allergies yet.").FontColor(Muted);
                    else
                    {
                        c.Item().PaddingBottom(4).Text($"{withDiet} of {profiles.Count} users set at least one ({Share(withDiet, profiles.Count)}).")
                            .FontSize(8).FontColor(Muted);
                        CountList(c, null, allergens);
                    }
                });
            });
        })).GeneratePdf();
    }

    // ---------- Building blocks ----------

    // Section title with a thin rule, content below
    private static Func<IContainer, IContainer> Section(string title) => container =>
    {
        IContainer body = null!;
        // Every section fits on one page, so never split one across two
        container.ShowEntire().Column(c =>
        {
            c.Item().BorderBottom(1).BorderColor(Track).PaddingBottom(3).Text(title).FontSize(12).SemiBold();
            body = c.Item().PaddingTop(6);
        });
        return body;
    };

    private static IContainer Cell(TableDescriptor t) => t.Cell().PaddingVertical(2);

    private static void HeaderRow(TableDescriptor t, params string[] titles)
    {
        t.Header(h =>
        {
            for (int i = 0; i < titles.Length; i++)
            {
                var cell = h.Cell().BorderBottom(1).BorderColor(Track).PaddingBottom(2);
                (i == 0 ? cell.AlignLeft() : cell.AlignRight()).Text(titles[i]).FontSize(8).SemiBold().FontColor(Muted);
            }
        });
    }

    private static void Tile(TableDescriptor t, string label, string value, string sub)
    {
        t.Cell().Padding(3).Background("#F5F7FC").Padding(8).Column(c =>
        {
            c.Item().Text(label).FontSize(8).FontColor(Muted);
            c.Item().Text(value).FontSize(15).Bold();
            c.Item().Text(sub).FontSize(7).FontColor(Muted);
        });
    }

    // Horizontal bar, `value` out of `max`
    private static void Bar(IContainer container, double value, double max, string color = Blue)
    {
        container.Height(7).Row(r =>
        {
            var fill = max > 0 ? Math.Clamp(value / max, 0, 1) : 0;
            if (fill > 0) r.RelativeItem((float)fill).Background(color);
            if (fill < 1) r.RelativeItem((float)(1 - fill)).Background(Track);
        });
    }

    private static void Meter(ColumnDescriptor c, string label, double value, double max, string right)
    {
        c.Item().PaddingTop(4).Row(r =>
        {
            r.RelativeItem().Text(label).SemiBold();
            r.AutoItem().Text(right);
        });
        c.Item().PaddingTop(2).Element(e => Bar(e, value, max));
    }

    private static void CountList(ColumnDescriptor c, string? title, IEnumerable<(string Label, int Count)> items)
    {
        var list = items.ToList();
        var max = list.Select(i => i.Count).DefaultIfEmpty(0).Max();
        if (title != null) c.Item().Text(title.ToUpperInvariant()).FontSize(8).SemiBold().FontColor(Muted);
        foreach (var (label, count) in list)
        {
            c.Item().PaddingTop(3).Row(r =>
            {
                r.RelativeItem().Text(label).FontSize(9);
                r.AutoItem().Text(count.ToString("N0")).FontSize(9);
            });
            c.Item().PaddingTop(1).Element(e => Bar(e, count, max));
        }
    }

    private static string HeatColor(int count, int max)
    {
        if (count == 0 || max == 0) return "#F1F3F8";
        // Blend brand blue over white by count (PDF colors here are opaque)
        var a = 0.15 + 0.85 * count / max;
        static int Mix(int channel, double alpha) => (int)Math.Round(255 - (255 - channel) * alpha);
        return $"#{Mix(0x4A, a):X2}{Mix(0x6C, a):X2}{Mix(0xF7, a):X2}";
    }

    private static string Share(int part, int whole) => whole > 0 ? ((double)part / whole).ToString("P0") : "–";
}
