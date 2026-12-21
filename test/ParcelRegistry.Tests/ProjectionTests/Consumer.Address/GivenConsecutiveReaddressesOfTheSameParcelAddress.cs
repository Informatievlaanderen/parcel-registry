namespace ParcelRegistry.Tests.ProjectionTests.Consumer.Address
{
    using System;
    using System.Linq;
    using System.Threading;
    using System.Threading.Tasks;
    using Api.BackOffice.Abstractions;
    using Autofac;
    using AutoFixture;
    using Be.Vlaanderen.Basisregisters.GrAr.Contracts.AddressRegistry;
    using Be.Vlaanderen.Basisregisters.GrAr.Provenance;
    using Builders;
    using Fixtures;
    using FluentAssertions;
    using Microsoft.EntityFrameworkCore;
    using Microsoft.Extensions.Logging.Abstractions;
    using Moq;
    using NodaTime;
    using Parcel;
    using ParcelRegistry.Consumer.Address.Projections;
    using Tests.BackOffice;
    using Xunit;
    using Xunit.Abstractions;
    using Provenance = Be.Vlaanderen.Basisregisters.GrAr.Contracts.Common.Provenance;

    /// <summary>
    /// Reproduces a parcel that does not follow the third readdress in a chain A → B → C → D.
    ///
    /// Unlike <see cref="CommandHandlingKafkaProjectionTests"/>, which mocks both the command handler and
    /// <see cref="IParcels"/>, this test runs the real command pipeline on an in-memory event store and gives
    /// the projection the root container, as BackOfficeConsumer does in production.
    ///
    /// The consumer used to read the parcel back after each readdress through one IParcels for its whole
    /// lifetime. That repository's unit of work returned the parcel as first read, so after B → C the
    /// backoffice relations kept B instead of C, and C → D found no parcel to readdress.
    /// </summary>
    public sealed class GivenConsecutiveReaddressesOfTheSameParcelAddress : ParcelRegistryTest
    {
        private const int AddressA = 100;
        private const int AddressB = 200;
        private const int AddressC = 300;
        private const int AddressD = 400;

        private readonly FakeBackOfficeContext _backOfficeContext;

        public GivenConsecutiveReaddressesOfTheSameParcelAddress(ITestOutputHelper testOutputHelper)
            : base(testOutputHelper)
        {
            Fixture.Customize(new InfrastructureCustomization());

            _backOfficeContext = new FakeBackOfficeContextFactory(dispose: false).CreateDbContext([]);
        }

        [Fact]
        public async Task ThenParcelFollowsEveryReaddress()
        {
            // Arrange: parcel with address A, in the event store and in the backoffice relations.
            var importParcel = new ImportParcelBuilder(Fixture).WithAddress(AddressA).Build();
            DispatchArrangeCommand(importParcel);
            var parcelId = importParcel.ParcelId;

            _backOfficeContext.ParcelAddressRelations.Add(
                new ParcelAddressRelation(parcelId, new AddressPersistentLocalId(AddressA)));
            await _backOfficeContext.SaveChangesAsync();

            var backOfficeContextFactory = new Mock<IDbContextFactory<BackOfficeContext>>();
            backOfficeContextFactory
                .Setup(x => x.CreateDbContextAsync(It.IsAny<CancellationToken>()))
                .ReturnsAsync(_backOfficeContext);

            // As in BackOfficeConsumer: the projection gets the consumer's long-lived (here: root) scope.
            var projection = new CommandHandlingKafkaProjection(backOfficeContextFactory.Object, Container);
            var projector = new Be.Vlaanderen.Basisregisters.ProjectionHandling.Connector.ConnectedProjector<CommandHandler>(
                Be.Vlaanderen.Basisregisters.ProjectionHandling.Connector.Resolve.WhenEqualToHandlerMessageType(projection.Handlers));
            var commandHandler = new DispatchingCommandHandler(Container);

            // Act: three separate readdresses, A → B, B → C, C → D, each in its own message.
            var now = SystemClock.Instance.GetCurrentInstant();
            await projector.ProjectAsync(commandHandler, Readdress(AddressA, AddressB, now), CancellationToken.None);
            await projector.ProjectAsync(commandHandler, Readdress(AddressB, AddressC, now.Plus(Duration.FromMinutes(1))), CancellationToken.None);
            await projector.ProjectAsync(commandHandler, Readdress(AddressC, AddressD, now.Plus(Duration.FromMinutes(2))), CancellationToken.None);

            // Assert: read the aggregate in a fresh scope, so nothing comes from the consumer's cache.
            await using var assertScope = Container.BeginLifetimeScope();
            var parcel = await assertScope.Resolve<IParcels>().GetAsync(new ParcelStreamId(parcelId), CancellationToken.None);

            parcel.AddressPersistentLocalIds
                .Select(x => (int)x)
                .Should().BeEquivalentTo(
                    new[] { AddressD },
                    "the parcel should follow A → B → C → D, so the event store should hold a ParcelAddressesWereReaddressed for C → D");

            _backOfficeContext.ParcelAddressRelations
                .Where(x => x.ParcelId == parcelId)
                .Select(x => x.AddressPersistentLocalId)
                .ToList()
                .Should().BeEquivalentTo(
                    new[] { AddressD },
                    "the backoffice relations should stay in step with the aggregate after every readdress");
        }

        private StreetNameWasReaddressed Readdress(int source, int destination, Instant timestamp)
            => new StreetNameWasReaddressed(
                Fixture.Create<int>(),
                [
                    new AddressHouseNumberReaddressedData(
                        destination,
                        // Only source and destination matter to this projection; the rest is filler.
                        new ReaddressedAddressData(
                            source,
                            destination,
                            true,
                            Fixture.Create<string>(),
                            Fixture.Create<string>(),
                            Fixture.Create<string>(),
                            Fixture.Create<string>(),
                            Fixture.Create<string>(),
                            Fixture.Create<string>(),
                            Fixture.Create<string>(),
                            true),
                        [])
                ],
                new Provenance(
                    timestamp.ToString(),
                    Application.AddressRegistry.ToString(),
                    Modification.Update.ToString(),
                    Organisation.Aiv.ToString(),
                    "readdress"));

        /// <summary>
        /// The production CommandHandler, except that HandleIdempotent dispatches through the plain command
        /// handler resolver, because the test container has no idempotency store. Each command still runs in a
        /// new lifetime scope, as in production.
        /// </summary>
        private sealed class DispatchingCommandHandler : CommandHandler
        {
            public DispatchingCommandHandler(ILifetimeScope container)
                : base(container, new NullLoggerFactory())
            { }

            public override Task HandleIdempotent<T>(T command, CancellationToken cancellationToken)
                => Handle(command, cancellationToken);
        }
    }
}
