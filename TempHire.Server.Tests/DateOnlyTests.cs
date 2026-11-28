using Breeze.Core;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using TempHire.Model;
using Xunit;

namespace TempHire.Server.Tests;

/// <summary>
/// Date of birth, hire date and a job's From and To are calendar dates: <see cref="DateOnly"/>, a
/// SQL <c>date</c>.  As <see cref="DateTime"/> they went to the client without a time zone
/// ("2005-08-04T00:00:00.0000000"), which Breeze reads as UTC midnight because of the fractional
/// seconds, so every seeded date showed as the day before west of Greenwich.  As <c>DateOnly</c> in the metadata, Breeze's
/// <c>DataType.DateOnly</c> reads "2005-08-04" as that day in the browser's time zone and sends a
/// changed date back the same way.
/// </summary>
public sealed class DateOnlyTests : IDisposable
{
    private readonly SaveFixture _db = new();

    public void Dispose() => _db.Dispose();

    [Theory]
    [InlineData(nameof(StaffingResource), nameof(StaffingResource.DateOfBirth))]
    [InlineData(nameof(StaffingResource), nameof(StaffingResource.HireDate))]
    [InlineData(nameof(WorkExperienceItem), nameof(WorkExperienceItem.From))]
    [InlineData(nameof(WorkExperienceItem), nameof(WorkExperienceItem.To))]
    public void The_metadata_declares_the_dates_DateOnly(string type, string property)
    {
        var dataProperty = _db.Metadata()["structuralTypes"]!
            .Single(t => (string)t["shortName"] == type)["dataProperties"]!
            .Single(p => (string)p["nameOnServer"] == property);

        Assert.Equal("DateOnly", (string)dataProperty["dataType"]);
        // Breeze leaves out the date validator a DateTime gets; the client needs it to catch a date
        // that isn't one.
        Assert.Contains("date", dataProperty["validators"]!.Select(v => (string)v["name"]));
    }

    [Fact]
    public void The_dates_go_to_the_client_without_a_time()
    {
        // The settings Program.cs gives MVC, which serializes query results.
        var settings = JsonSerializationFns.UpdateWithDefaults(new JsonSerializerSettings());
        var resource = new StaffingResource { DateOfBirth = new DateOnly(1963, 8, 30), HireDate = new DateOnly(2010, 2, 1) };
        var job = new WorkExperienceItem { From = new DateOnly(2005, 8, 4), To = null };

        var resourceJson = JObject.Parse(JsonConvert.SerializeObject(resource, settings));
        var jobJson = JObject.Parse(JsonConvert.SerializeObject(job, settings));

        Assert.Equal("1963-08-30", resourceJson.Value<string>("DateOfBirth"));
        Assert.Equal("2010-02-01", resourceJson.Value<string>("HireDate"));
        Assert.Equal("2005-08-04", jobJson.Value<string>("From"));
        Assert.Equal(JTokenType.Null, jobJson["To"]!.Type);
    }

    [Fact]
    public async Task A_date_the_client_sends_is_stored_as_that_day()
    {
        var (resource, _, _) = _db.StoreValidResource();
        var job = SaveFixture.Job(resource.Id, new DateOnly(2000, 1, 1), null);
        var bundle = new SaveBundle().Add(job).Build();

        // As Breeze's DataType.DateOnly sends them: the local date, no time.
        var sent = (JObject)bundle["entities"]![0]!;
        sent["From"] = "2005-08-04";
        sent["To"] = "2009-12-21";
        await _db.SaveAsync(bundle);

        var stored = _db.Load<WorkExperienceItem>(job.Id);
        Assert.Equal((new DateOnly(2005, 8, 4), new DateOnly(2009, 12, 21)), (stored.From, stored.To));
    }
}
