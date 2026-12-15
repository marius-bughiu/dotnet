// Copyright (c) .NET Foundation. All rights reserved.
// Licensed under the Apache License, Version 2.0. See License.txt in the project root for license information.

#nullable enable

using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;

namespace NuGet.Configuration
{
    internal class SearchTree
    {
        private readonly SearchNode _root;

        internal SearchTree(PackageSourceMapping configuration)
        {
            if (configuration == null)
            {
                throw new ArgumentNullException(nameof(configuration));
            }

            _root = new SearchNode();

            foreach (KeyValuePair<string, IReadOnlyList<string>> patternsPerSource in configuration.Patterns)
            {
                foreach (string namespaceId in patternsPerSource.Value)
                {
                    Add(patternsPerSource.Key, namespaceId);
                }
            }
        }

        [SuppressMessage("Globalization", "CA1308:Normalize strings to uppercase", Justification = "SearchForPattern returns normalized lowercase patterns.")]
        private static string NormalizePattern(string value)
        {
            return value.ToLowerInvariant().Trim();
        }

        private void Add(string packageSourceKey, string packagePattern)
        {
            SearchNode currentNode = _root;

            if (string.IsNullOrWhiteSpace(packagePattern))
            {
                throw new ArgumentException(Resources.Argument_Cannot_Be_Null_Empty_Or_WhiteSpaceOnly, nameof(packagePattern));
            }

            // To prevent from unwanted behaviour.
            if (packagePattern.Length > PackageSourceMapping.PackageIdMaxLength)
            {
                throw new ArgumentOutOfRangeException(nameof(packagePattern));
            }

            packageSourceKey = packageSourceKey.Trim();
            packagePattern = NormalizePattern(packagePattern);

            for (int i = 0; i < packagePattern.Length; i++)
            {
                char c = packagePattern[i];

                if (c == '*')
                {
                    // An exact ID and a prefix can share this node but select different sources.
                    currentNode.PrefixSources ??= new List<string>();
                    currentNode.PrefixSources.Add(packageSourceKey);
                    return;
                }

                if (!currentNode.Children.ContainsKey(c))
                {
                    currentNode.Children[c] = new SearchNode();
                }

                currentNode = currentNode.Children[c];
            }

            if (currentNode.PackageSources == null)
            {
                currentNode.PackageSources = new List<string>();
            }

            currentNode.PackageSources.Add(packageSourceKey);
        }

        /// <summary>
        /// Finds the pattern in <see cref="PackageSourceMapping.Patterns"/> which satisfies the <paramref name="term"/>.
        /// Patterns are all lowercase and include glob (`*`) characters.
        /// </summary>
        /// <param name="term">Term to search for in <see cref="PackageSourceMapping.Patterns"/>.</param>
        /// <returns>Found <see cref="PackageSourceMapping.Patterns"/> which satisfies the <paramref name="term"/>, or `null`.</returns>
        public string? SearchForPattern(string term)
        {
            string normalizedTerm = NormalizeSearchTerm(term);
            var match = FindMatch(normalizedTerm, out int? prefixLength);
            if (match == null)
            {
                return null;
            }

            return prefixLength.HasValue ? normalizedTerm.Substring(0, prefixLength.Value) + "*" : normalizedTerm;
        }

        /// <summary>
        /// Get package source names with matching prefix "term" from package source mapping section.
        /// </summary>
        /// <param name="term">Search term. Cannot be null, empty, or whitespace only. </param>
        /// <returns>Package source names with matching prefix "term" from package source mapping section.</returns>
        /// <exception cref="ArgumentException"> if <paramref name="term"/> is null, empty, or whitespace only.</exception>
        public IReadOnlyList<string> GetConfiguredPackageSources(string term)
        {
            return FindMatch(NormalizeSearchTerm(term), out _) ?? Array.Empty<string>();
        }

        private static string NormalizeSearchTerm(string term)
        {
            if (string.IsNullOrWhiteSpace(term))
            {
                throw new ArgumentException(Resources.Argument_Cannot_Be_Null_Empty_Or_WhiteSpaceOnly, nameof(term));
            }

            return NormalizePattern(term);
        }

        private IReadOnlyList<string>? FindMatch(string term, out int? prefixLength)
        {
            SearchNode currentNode = _root;
            var prefixSources = _root.PrefixSources;
            prefixLength = 0;

            for (int i = 0; i < term.Length; i++)
            {
                if (!currentNode.Children.TryGetValue(term[i], out var child))
                {
                    return prefixSources;
                }

                currentNode = child;
                if (currentNode.PrefixSources != null)
                {
                    prefixSources = currentNode.PrefixSources;
                    prefixLength = i + 1;
                }
            }

            if (currentNode.PackageSources != null)
            {
                prefixLength = null;
                return currentNode.PackageSources;
            }

            return prefixSources;
        }
    }
}
