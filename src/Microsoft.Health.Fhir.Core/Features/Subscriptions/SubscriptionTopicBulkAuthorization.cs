// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using EnsureThat;
using Microsoft.Health.Core.Features.Security.Authorization;
using Microsoft.Health.Fhir.Core.Configs;
using Microsoft.Health.Fhir.Core.Features.Search;
using Microsoft.Health.Fhir.Core.Features.Security;
using Microsoft.Health.Fhir.Core.Features.Security.Authorization;

namespace Microsoft.Health.Fhir.Core.Features.Subscriptions
{
    /// <summary>
    /// Checks the <see cref="DataActions.SubscriptionTopic"/> permission for bulk operations (ADR-2611). Their jobs write straight to
    /// the data store, so the permission checked on API writes is checked when the job is created, whenever it may reach topics.
    /// </summary>
    public static class SubscriptionTopicBulkAuthorization
    {
        /// <summary>
        /// Throws when subscriptions are enabled, the job may reach topics, and the caller lacks the permission. A job may reach topics
        /// when it runs on the topic resource type (every <c>Basic</c> on R4) or on every type, or uses <c>_include</c> or
        /// <c>_revinclude</c>, unless the topic resource type is excluded.
        /// </summary>
        /// <param name="authorizationService">The authorization service.</param>
        /// <param name="configuration">The subscriptions configuration.</param>
        /// <param name="converter">The subscription model converter.</param>
        /// <param name="resourceType">The job's resource type, or null for every type.</param>
        /// <param name="searchParameters">The job's search parameters.</param>
        /// <param name="excludedResourceTypes">Resource types the job skips, or null.</param>
        /// <param name="cancellationToken">The cancellation token.</param>
        /// <returns>A task.</returns>
        /// <exception cref="Exceptions.UnauthorizedFhirActionException">The job may reach topics and the caller lacks the permission.</exception>
        public static async Task CheckBulkOperationAccessAsync(
            this IAuthorizationService<DataActions> authorizationService,
            SubscriptionsConfiguration configuration,
            ISubscriptionModelConverter converter,
            string resourceType,
            IEnumerable<Tuple<string, string>> searchParameters,
            IEnumerable<string> excludedResourceTypes,
            CancellationToken cancellationToken)
        {
            EnsureArg.IsNotNull(authorizationService, nameof(authorizationService));
            EnsureArg.IsNotNull(configuration, nameof(configuration));
            EnsureArg.IsNotNull(converter, nameof(converter));

            if (MayReachTopics(configuration, converter, resourceType, searchParameters, excludedResourceTypes))
            {
                await authorizationService.CheckAccess(DataActions.SubscriptionTopic, throwException: true, cancellationToken);
            }
        }

        private static bool MayReachTopics(
            SubscriptionsConfiguration configuration,
            ISubscriptionModelConverter converter,
            string resourceType,
            IEnumerable<Tuple<string, string>> searchParameters,
            IEnumerable<string> excludedResourceTypes)
        {
            if (!configuration.Enabled || !converter.IsSupported)
            {
                return false;
            }

            // Excluded types are filtered from included resources too.
            if (excludedResourceTypes?.Contains(converter.TopicResourceType, StringComparer.OrdinalIgnoreCase) == true)
            {
                return false;
            }

            return string.IsNullOrEmpty(resourceType)
                || string.Equals(resourceType, converter.TopicResourceType, StringComparison.Ordinal)
                || (searchParameters?.Any(p =>
                    p.Item1.StartsWith(SearchParameterNames.Include, StringComparison.Ordinal) ||
                    p.Item1.StartsWith(KnownQueryParameterNames.ReverseInclude, StringComparison.Ordinal)) ?? false);
        }
    }
}
