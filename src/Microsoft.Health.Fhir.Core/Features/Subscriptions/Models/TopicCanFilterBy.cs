// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------

using System;
using System.Collections.Generic;
using System.Linq;

namespace Microsoft.Health.Fhir.Core.Features.Subscriptions.Models
{
    /// <summary>
    /// A filter a topic allows subscribers to apply.
    /// </summary>
    public sealed class TopicCanFilterBy
    {
        // The search comparators, which R4B lists among its canFilterBy modifier codes.
        private static readonly HashSet<string> ComparatorCodes = new(StringComparer.Ordinal) { "eq", "ne", "gt", "lt", "ge", "le", "sa", "eb", "ap" };

        private readonly bool? _restrictsComparators;
        private readonly bool? _restrictsModifiers;

        public string Description { get; init; }

        public string Resource { get; init; }

        public string FilterParameter { get; init; }

        public IReadOnlyList<string> Comparators { get; init; } = [];

        public IReadOnlyList<string> Modifiers { get; init; } = [];

        /// <summary>
        /// Gets a value indicating whether only the <see cref="Comparators"/> (and <c>eq</c>) are allowed. By default, when the list is not empty.
        /// </summary>
        public bool RestrictsComparators
        {
            get => _restrictsComparators ?? Comparators.Count > 0;
            init => _restrictsComparators = value;
        }

        /// <summary>
        /// Gets a value indicating whether only the <see cref="Modifiers"/> are allowed. By default, when the list is not empty.
        /// </summary>
        public bool RestrictsModifiers
        {
            get => _restrictsModifiers ?? Modifiers.Count > 0;
            init => _restrictsModifiers = value;
        }

        /// <summary>
        /// Creates a filter from a single list of allowed operators, as R4B <c>canFilterBy.modifier</c> holds them: search comparators
        /// and modifiers together. An empty list allows every operator; otherwise only the listed comparators and modifiers are allowed.
        /// </summary>
        /// <param name="description">The description.</param>
        /// <param name="resource">The resource the filter applies to.</param>
        /// <param name="filterParameter">The filter parameter.</param>
        /// <param name="operators">The allowed operator codes.</param>
        /// <returns>The filter.</returns>
        public static TopicCanFilterBy FromCombinedOperators(string description, string resource, string filterParameter, IEnumerable<string> operators)
        {
            List<string> codes = operators?.Where(o => !string.IsNullOrEmpty(o)).Distinct(StringComparer.Ordinal).ToList() ?? [];
            return new TopicCanFilterBy
            {
                Description = description,
                Resource = resource,
                FilterParameter = filterParameter,
                Comparators = codes.Where(ComparatorCodes.Contains).ToList(),
                Modifiers = codes.Where(c => !ComparatorCodes.Contains(c)).ToList(),
                RestrictsComparators = codes.Count > 0,
                RestrictsModifiers = codes.Count > 0,
            };
        }
    }
}
