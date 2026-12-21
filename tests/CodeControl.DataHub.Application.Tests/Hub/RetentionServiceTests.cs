#pragma warning disable xUnit1051 // configuração/verificação de mocks do NSubstitute
using CodeControl.DataHub.Application.Abstractions;
using CodeControl.DataHub.Application.Persistence;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using NSubstitute;
using Shouldly;

namespace CodeControl.DataHub.Application.Tests.Hub;

public class RetentionServiceTests
{
    private readonly IReadingRepository _repository = Substitute.For<IReadingRepository>();
    private readonly FakeTimeProvider _time = new(new DateTimeOffset(2026, 12, 21, 0, 0, 0, TimeSpan.Zero));

    [Fact]
    public async Task DeletesReadingsOlderThanConfiguredDays()
    {
        _repository.DeleteOlderThanAsync(default, default).ReturnsForAnyArgs(42);
        var sut = new RetentionService(_repository, _time, Options.Create(new RetentionOptions { Days = 30 }));

        var deleted = await sut.RunOnceAsync(TestContext.Current.CancellationToken);

        deleted.ShouldBe(42);
        await _repository.Received(1).DeleteOlderThanAsync(new DateTimeOffset(2026, 11, 21, 0, 0, 0, TimeSpan.Zero), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Disabled_DoesNothing()
    {
        var sut = new RetentionService(_repository, _time, Options.Create(new RetentionOptions { Enabled = false }));

        (await sut.RunOnceAsync(TestContext.Current.CancellationToken)).ShouldBe(0);
        await _repository.DidNotReceiveWithAnyArgs().DeleteOlderThanAsync(default, default);
    }
}
