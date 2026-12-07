using Verbara.Platform.Storage.TestSupport;
using Verbara.Platform.Surveys;

namespace Verbara.Platform.Storage.InMemory.Tests;

/// <summary><see cref="SurveyResponseOneRatingContract"/> against <see cref="InMemorySurveyResponseStore"/>.</summary>
public sealed class InMemorySurveyResponseOneRatingTests : SurveyResponseOneRatingContract
{
    protected override Task<ISurveyResponseStore> NewStoreAsync() =>
        Task.FromResult<ISurveyResponseStore>(new InMemorySurveyResponseStore());
}
