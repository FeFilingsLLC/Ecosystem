using System;
using System.Collections.Generic;
using System.Linq;

namespace ES.Central.Ui
{
    /// <summary>One row in the corpus tree: a folder holds children, a file is a document.</summary>
    public sealed record DocNode(string Name, string Path, bool IsFolder, string Title, long Bytes,
                                 List<DocNode> Children, int FileCount);

    /// <summary>
    /// Turns the manifest's flat list of paths into the tree the owner asked for.
    ///
    /// The panel used to group documents by their directory as a flat list — every file at the same
    /// depth, under a heading — which reads as a wall once the corpus passes a few dozen documents.
    /// A path IS a hierarchy, so it is shown as one.
    ///
    /// Folders come before files at each level, both in case-insensitive name order, and a folder
    /// carries the number of documents beneath it so a collapsed branch still says how much is inside.
    /// </summary>
    public static class DocumentTree
    {
        public static List<DocNode> Build(IEnumerable<KbDocument> documents)
        {
            var root = new Branch(string.Empty, string.Empty, isFolder: true);

            foreach (KbDocument document in documents ?? Enumerable.Empty<KbDocument>())
            {
                if (string.IsNullOrWhiteSpace(document.Path)) continue;

                string[] parts = document.Path.Split('/', StringSplitOptions.RemoveEmptyEntries);
                if (parts.Length == 0) continue;

                Branch branch = root;

                for (int i = 0; i < parts.Length - 1; i++)
                {
                    string path = string.Join("/", parts.Take(i + 1));

                    if (!branch.Children.TryGetValue(parts[i], out Branch child))
                    {
                        child = new Branch(parts[i], path, isFolder: true);
                        branch.Children[parts[i]] = child;
                    }

                    branch = child;
                }

                string name = parts[^1];

                branch.Children[name] = new Branch(name, document.Path, isFolder: false)
                {
                    Title = document.Title,
                    Bytes = document.Bytes
                };
            }

            return Freeze(root);
        }

        /// <summary>Every folder path in the tree — used to start the top level expanded.</summary>
        public static IEnumerable<string> FolderPaths(IEnumerable<DocNode> nodes, int depth = 0)
        {
            foreach (DocNode node in nodes ?? Enumerable.Empty<DocNode>())
            {
                if (!node.IsFolder) continue;

                yield return node.Path;

                foreach (string inner in FolderPaths(node.Children, depth + 1))
                    yield return inner;
            }
        }

        /// <summary>The children of a container, folders first and each level in name order.</summary>
        static List<DocNode> Freeze(Branch container)
        {
            var nodes = new List<DocNode>();

            foreach (Branch child in container.Children.Values
                                           .Where(c => c.IsFolder)
                                           .OrderBy(c => c.Name, StringComparer.OrdinalIgnoreCase))
                nodes.Add(FreezeFolder(child));

            foreach (Branch child in container.Children.Values
                                           .Where(c => !c.IsFolder)
                                           .OrderBy(c => c.Name, StringComparer.OrdinalIgnoreCase))
                nodes.Add(new DocNode(child.Name, child.Path, false, child.Title, child.Bytes,
                                      new List<DocNode>(), 0));

            return nodes;
        }

        static DocNode FreezeFolder(Branch folder)
        {
            List<DocNode> children = Freeze(folder);
            int count = children.Sum(c => c.IsFolder ? c.FileCount : 1);

            return new DocNode(folder.Name, folder.Path, true, null, 0, children, count);
        }

        sealed class Branch
        {
            public Branch(string name, string path, bool isFolder)
            {
                Name = name;
                Path = path;
                IsFolder = isFolder;
            }

            public string Name { get; }
            public string Path { get; }
            public bool IsFolder { get; }
            public string Title { get; set; }
            public long Bytes { get; set; }
            public SortedDictionary<string, Branch> Children { get; } =
                new SortedDictionary<string, Branch>(StringComparer.OrdinalIgnoreCase);
        }
    }
}
