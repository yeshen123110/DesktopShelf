using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Xml.Linq;

namespace DesktopShelf
{
    internal sealed class ShelfLayout
    {
        public static readonly StringComparer PathComparer = StringComparer.OrdinalIgnoreCase;
        private static readonly string FilePath = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "DesktopShelf", "layout.xml");

        public readonly List<string> Order = new List<string>();
        public readonly HashSet<string> Hidden = new HashSet<string>(PathComparer);
        public readonly List<DesktopItem> Added = new List<DesktopItem>();

        public static ShelfLayout Load()
        {
            var layout = new ShelfLayout();
            if (!File.Exists(FilePath))
                return layout;

            XElement root = XDocument.Load(FilePath).Root;
            if (root == null || root.Name != "layout")
                throw new InvalidDataException("侧栏布局文件格式不正确。");

            layout.Order.AddRange(root.Elements("order").Select(element => element.Value).Distinct(PathComparer));
            layout.Hidden.UnionWith(root.Elements("hidden").Select(element => element.Value));
            foreach (var item in root.Elements("added"))
            {
                string path = (string)item.Attribute("path");
                string name = (string)item.Attribute("name");
                if (!string.IsNullOrWhiteSpace(path)
                    && !layout.Added.Any(existing => PathComparer.Equals(existing.Path, path)))
                    layout.Added.Add(new DesktopItem { Path = path, Name = name ?? path });
            }
            return layout;
        }

        public ShelfLayout Copy()
        {
            var copy = new ShelfLayout();
            copy.Order.AddRange(Order);
            copy.Hidden.UnionWith(Hidden);
            copy.Added.AddRange(Added);
            return copy;
        }

        public List<DesktopItem> Arrange(IEnumerable<DesktopItem> desktop)
        {
            var positions = new Dictionary<string, int>(PathComparer);
            for (int i = 0; i < Order.Count; i++)
                positions[Order[i]] = i;
            return desktop.Concat(Added)
                .Where(item => !Hidden.Contains(item.Path))
                .GroupBy(item => item.Path, PathComparer).Select(group => group.First())
                .OrderBy(item =>
                {
                    int index;
                    return positions.TryGetValue(item.Path, out index) ? index : int.MaxValue;
                }).ToList();
        }

        public void Save()
        {
            Directory.CreateDirectory(Path.GetDirectoryName(FilePath));
            string temporary = FilePath + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                new XElement("layout",
                    Order.Select(path => new XElement("order", path)),
                    Hidden.Select(path => new XElement("hidden", path)),
                    Added.Select(item => new XElement("added", new XAttribute("path", item.Path),
                        new XAttribute("name", item.Name)))).Save(temporary);
                if (File.Exists(FilePath))
                    File.Replace(temporary, FilePath, null);
                else
                    File.Move(temporary, FilePath);
            }
            finally { File.Delete(temporary); }
        }
    }
}
