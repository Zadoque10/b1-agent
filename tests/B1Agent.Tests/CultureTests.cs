using System.Globalization;
using B1Agent.Core.Agent;
using B1Agent.Core.Insights;
using B1Agent.Core.SapB1;

namespace B1Agent.Tests;

/// <summary>What reaches the user, the model and Service Layer must not depend on the server's regional settings.</summary>
public class CultureTests
{
    // Brazil and Germany write 2.000,00. Thailand and Saudi Arabia also use another calendar, so the year changes.
    public static TheoryData<string> Cultures => ["en-US", "pt-BR", "de-DE", "th-TH", "ar-SA"];

    private static async Task InCulture(string name, Func<Task> test)
    {
        var previous = CultureInfo.CurrentCulture;
        CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo(name);
        try { await test(); }
        finally { CultureInfo.CurrentCulture = previous; }
    }

    [Theory, MemberData(nameof(Cultures))]
    public Task Credit_reasons_read_the_same_in_every_culture(string culture) => InCulture(culture, () =>
    {
        var customer = new BusinessPartnerDetail("C1", "Acme", "Customer", 15_000, 20_000, 4_000, null, null, null, 1);
        var check = Calculations.Credit(customer, [], 3_000, new PolicyOptions());

        Assert.Equal("The order would take exposure to 22,000.00, 2,000.00 over the 20,000.00 credit limit.", Assert.Single(check.Reasons));
        return Task.CompletedTask;
    });

    [Theory, MemberData(nameof(Cultures))]
    public Task Availability_summary_reads_the_same_in_every_culture_and_keeps_fractions(string culture) => InCulture(culture, () =>
    {
        var stock = new ItemStock("A1", "Cable (m)", 1_200.5m, []);
        var result = Calculations.Availability(stock, [new IncomingSupply(1, "Acme", "01", 100, new DateOnly(2026, 10, 20))], 1_250.25m, null, Demo.Today);

        Assert.StartsWith("Not today: 1,200.5 available across all warehouses now. The full 1,250.25 can ship from 2026-10-20", result.Summary);
        return Task.CompletedTask;
    });

    [Theory, MemberData(nameof(Cultures))]
    public Task Demo_company_and_system_prompt_use_Gregorian_dates_in_every_culture(string culture) => InCulture(culture, async () =>
    {
        var brief = await new Demo().Insights.GetDailyBriefAsync();

        Assert.Equal(9, brief.OverdueInvoices);
        Assert.Contains("Today is 2026-10-08.", SystemPrompt.Build(Demo.Today));
    });

    [Theory, MemberData(nameof(Cultures))]
    public Task Service_Layer_filters_use_Gregorian_dates_in_every_culture(string culture) => InCulture(culture, () =>
    {
        Assert.Equal("2026-10-08", SlMapper.FormatDate(Demo.Today));
        return Task.CompletedTask;
    });
}
