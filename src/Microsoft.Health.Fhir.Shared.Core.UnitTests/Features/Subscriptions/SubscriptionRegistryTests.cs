// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------

#if !Stu3

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Hl7.Fhir.Model;
using Hl7.Fhir.Serialization;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Health.Fhir.Core.Configs;
using Microsoft.Health.Fhir.Core.Extensions;
using Microsoft.Health.Fhir.Core.Features.Persistence;
using Microsoft.Health.Fhir.Core.Features.Subscriptions;
using Microsoft.Health.Fhir.Core.Features.Subscriptions.Authorization;
using Microsoft.Health.Fhir.Core.Features.Subscriptions.Models;
using Microsoft.Health.Fhir.Core.Features.Subscriptions.Persistence;
using Microsoft.Health.Fhir.Core.Features.Subscriptions.Registry;
using Microsoft.Health.Fhir.Core.Models;
using Microsoft.Health.Fhir.Tests.Common;
using Microsoft.Health.Test.Utilities;
using Xunit;
using Task = System.Threading.Tasks.Task;

namespace Microsoft.Health.Fhir.Core.UnitTests.Features.Subscriptions
{
    [Trait(Traits.OwningTeam, OwningTeam.Fhir)]
    [Trait(Traits.Category, Categories.Subscriptions)]
    public class SubscriptionRegistryTests : IClassFixture<SubscriptionTestFixture>
    {
        private readonly SubscriptionTestFixture _fixture;

        public SubscriptionRegistryTests(SubscriptionTestFixture fixture)
        {
            _fixture = fixture;
        }

        [Fact]
        public async Task GivenCallersQueuedBehindARefresh_WhenItCompletes_ThenTheyReuseItsSnapshotInsteadOfReloading()
        {
            // Arrange
            var converter = new SubscriptionModelConverter();
            var loader = new GatedLoader(new InMemorySubscriptionResources(converter));
            var registry = new SubscriptionRegistry(loader, converter, new InMemorySubscriptionStore(), _fixture.CreateValidator(new SubscriptionsConfiguration { Enabled = true }), NullLogger<SubscriptionRegistry>.Instance);
            TimeSpan maxAge = TimeSpan.FromHours(1);

            // Act
            Task<SubscriptionRegistrySnapshot> first = registry.GetAsync(maxAge, CancellationToken.None);
            await loader.Entered.Task;
            List<Task<SubscriptionRegistrySnapshot>> queued = Enumerable.Range(0, 5).Select(_ => registry.GetAsync(maxAge, CancellationToken.None)).ToList();
            loader.Release.SetResult();
            SubscriptionRegistrySnapshot[] snapshots = await Task.WhenAll([first, .. queued]);

            // Assert
            Assert.Equal(1, loader.Loads);
            Assert.All(snapshots, s => Assert.Same(snapshots[0], s));
        }

        [Fact]
        public async Task GivenAnInvalidatedSnapshot_WhenACallerWasQueuedBehindTheRefresh_ThenItReloads()
        {
            // Arrange
            var converter = new SubscriptionModelConverter();
            var loader = new GatedLoader(new InMemorySubscriptionResources(converter));
            var registry = new SubscriptionRegistry(loader, converter, new InMemorySubscriptionStore(), _fixture.CreateValidator(new SubscriptionsConfiguration { Enabled = true }), NullLogger<SubscriptionRegistry>.Instance);
            TimeSpan maxAge = TimeSpan.FromHours(1);

            // Act: a write invalidates the registry while a refresh that may not include it is loading.
            Task<SubscriptionRegistrySnapshot> first = registry.GetAsync(maxAge, CancellationToken.None);
            await loader.Entered.Task;
            registry.Invalidate();
            Task<SubscriptionRegistrySnapshot> queued = registry.GetAsync(maxAge, CancellationToken.None);
            loader.Release.SetResult();
            await Task.WhenAll(first, queued);

            // Assert
            Assert.Equal(2, loader.Loads);
        }

        [Theory]
        [InlineData(25, true)] // 54 days after the grant: within 30 days of today, but past the lifetime counted from the grant
        [InlineData(0, false)] // 29 days after the grant
        public void GivenAStoredEndChangedOutsideTheApi_WhenRegistered_ThenTheMaximumLifetimeCountsFromTheGrant(int extraDays, bool invalid)
        {
            // Arrange: a 30-day lifetime and a grant captured 29 days ago. API writes cap end at day 30; a bulk update or $import does not.
            var converter = new SubscriptionModelConverter();
            var registry = new SubscriptionRegistry(new InMemorySubscriptionResources(converter), converter, new InMemorySubscriptionStore(), _fixture.CreateValidator(new SubscriptionsConfiguration { Enabled = true, MaxLifetimeDays = 30 }), NullLogger<SubscriptionRegistry>.Instance);
            ResourceElement resource = new FhirJsonParser().Parse<Resource>(SubscriptionResources.Subscription("http://example.org/topic", "https://hooks.example.com/notify", id: "s1", end: DateTimeOffset.UtcNow.AddDays(extraDays))).ToResourceElement();
            string hash = converter.ToSubscription(resource).ComputeContentHash();
            var state = new SubscriptionState
            {
                SubscriptionId = "s1",
                ContentHash = hash,
                Grant = new SubscriptionGrant { ContentHash = hash, CreatedUtc = DateTimeOffset.UtcNow.AddDays(-29) }.Serialize(),
            };

            // Act
            RegisteredSubscription registered = registry.Register(resource, new Dictionary<string, SubscriptionTopicInfo>(), state);

            // Assert
            Assert.Equal(invalid, registered.Errors.Contains(string.Format(System.Globalization.CultureInfo.InvariantCulture, Core.Resources.SubscriptionEndBeyondMaximum, 30)));
        }

        [Fact]
        public async Task GivenAnActivatedSubscription_WhenOnlyItsGrantIsReplaced_ThenThePumpSnapshotIsReloadedWithTheNewGrant()
        {
            // Arrange: a renewal by the same identity keeps the content and activation, so only the stored grant changes.
            var converter = new SubscriptionModelConverter();
            var store = new InMemorySubscriptionStore();
            var resources = new InMemorySubscriptionResources(converter);
            resources.Put(new FhirJsonParser().Parse<Resource>(SubscriptionResources.Subscription("http://example.org/topic", "https://hooks.example.com/notify", id: "s1")).ToResourceElement());
            var registry = new SubscriptionRegistry(resources, converter, store, _fixture.CreateValidator(new SubscriptionsConfiguration { Enabled = true }), NullLogger<SubscriptionRegistry>.Instance);
            await store.SaveGrantAsync("s1", "h", "{\"CompartmentId\":\"p1\"}", resourceVersion: 1, retirePendingEvents: false, CancellationToken.None);
            await store.ActivateAsync("s1", CancellationToken.None);
            SubscriptionRegistrySnapshot before = await registry.EnsureIncludesAsync(await store.GetStatesAsync(CancellationToken.None), CancellationToken.None);
            await store.SaveGrantAsync("s1", "h", "{\"CompartmentId\":\"p2\"}", resourceVersion: 2, retirePendingEvents: true, CancellationToken.None);

            // Act
            SubscriptionRegistrySnapshot after = await registry.EnsureIncludesAsync(await store.GetStatesAsync(CancellationToken.None), CancellationToken.None);

            // Assert
            Assert.NotSame(before, after);
            Assert.Equal("{\"CompartmentId\":\"p2\"}", after.ById["s1"].State.Grant);
        }

        private sealed class GatedLoader : ISubscriptionResourceLoader
        {
            private readonly ISubscriptionResourceLoader _inner;
            private int _loads;

            public GatedLoader(ISubscriptionResourceLoader inner)
            {
                _inner = inner;
            }

            public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

            public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

            public int Loads => _loads;

            public async System.Threading.Tasks.Task<IReadOnlyList<ResourceElement>> GetTopicsAsync(CancellationToken cancellationToken)
            {
                Interlocked.Increment(ref _loads);
                Entered.TrySetResult();
                await Release.Task;
                return await _inner.GetTopicsAsync(cancellationToken);
            }

            public System.Threading.Tasks.Task<IReadOnlyList<ResourceElement>> GetSubscriptionsAsync(CancellationToken cancellationToken) => _inner.GetSubscriptionsAsync(cancellationToken);

            public System.Threading.Tasks.Task<ResourceElement> GetSubscriptionAsync(string id, CancellationToken cancellationToken) => _inner.GetSubscriptionAsync(id, cancellationToken);

            public System.Threading.Tasks.Task<ResourceElement> GetResourceAsync(string resourceType, string id, CancellationToken cancellationToken) => _inner.GetResourceAsync(resourceType, id, cancellationToken);

            public System.Threading.Tasks.Task<IReadOnlyDictionary<ResourceKey, ResourceElement>> GetResourceVersionsAsync(IReadOnlyList<ResourceKey> keys, CancellationToken cancellationToken) => _inner.GetResourceVersionsAsync(keys, cancellationToken);
        }
    }
}

#endif
