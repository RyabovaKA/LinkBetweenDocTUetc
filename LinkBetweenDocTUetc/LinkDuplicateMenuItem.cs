using System;
using System.Collections.Generic;
using System.ComponentModel.Composition;
using System.IO;
using System.Linq;
using System.Reflection;
using Ascon.Pilot.SDK;
using Ascon.Pilot.SDK.Menu;

namespace LinkBetweenDocTUetc
{
    [Export(typeof(IMenu<ObjectsViewContext>))]
    public class DuplicateLinkContextMenuPlugin : IMenu<ObjectsViewContext>
    {
        private const string LINK_DUPLICATES_MENU_ITEM_NAME = "LinkDuplicatesMenuItem";
        private const string TargetTypeName = "in_doc"; 

        private readonly IObjectModifier _objectModifier;
        private byte[] _iconCache;

        [ImportingConstructor]
        public DuplicateLinkContextMenuPlugin(IObjectModifier objectModifier)
        {
            _objectModifier = objectModifier;
        }

        public void Build(IMenuBuilder builder, ObjectsViewContext context)
        {
            if (context.SelectedObjects == null || context.SelectedObjects.Count() < 2)
                return;

            var objects = context.SelectedObjects.ToList();

            if (AreObjectsValidIncomingDuplicates(objects))
            {
                var insertIndex = builder.ItemNames.Count();
                builder.AddItem(LINK_DUPLICATES_MENU_ITEM_NAME, insertIndex)
                       .WithHeader("Создать связи между документами")
                       .WithIcon(GetIcon("createlink.svg"));
            }
        }

        private byte[] GetIcon(string fileName)
        {
            if (_iconCache != null) return _iconCache;

            var assembly = Assembly.GetExecutingAssembly();
            var resourceName = assembly.GetManifestResourceNames()
                                       .FirstOrDefault(r => r.EndsWith(fileName, StringComparison.OrdinalIgnoreCase));

            if (string.IsNullOrEmpty(resourceName))
                return null;

            using (var stream = assembly.GetManifestResourceStream(resourceName))
            using (var ms = new MemoryStream())
            {
                stream?.CopyTo(ms);
                _iconCache = ms.ToArray();
                return _iconCache;
            }
        }

        public void OnMenuItemClick(string name, ObjectsViewContext context)
        {
            if (name == LINK_DUPLICATES_MENU_ITEM_NAME && context.SelectedObjects != null)
            {
                ExecuteLinking(context.SelectedObjects.ToList());
            }
        }

        private bool AreObjectsValidIncomingDuplicates(List<IDataObject> objects)
        {
            var firstObj = objects[0];

            if (firstObj?.Type?.Name != TargetTypeName) return false;
            if (!TryGetSignature(firstObj, out var baseSign)) return false;

            return objects.Skip(1).All(o =>
                o != null &&
                o.Type?.Name == TargetTypeName &&
                TryGetSignature(o, out var s) &&
                s == baseSign);
        }

        private void ExecuteLinking(List<IDataObject> objects)
        {
            bool hasChanges = false;
            for (int i = 0; i < objects.Count; i++)
            {
                for (int j = i + 1; j < objects.Count; j++)
                {
                    var a = objects[i];
                    var b = objects[j];

                    if (a == null || b == null) continue;

                    if (!a.Relations.Any(r => r.TargetId == b.Id && r.Type == ObjectRelationType.Custom))
                    {
                        var id = Guid.NewGuid();
                        _objectModifier.CreateLink(
                            new Relation { Id = id, TargetId = b.Id, Type = ObjectRelationType.Custom, Name = "Связь документов (вручную)" },
                            new Relation { Id = id, TargetId = a.Id, Type = ObjectRelationType.Custom, Name = "Связь документов (вручную)" });
                        hasChanges = true;
                    }
                }
            }

            if (hasChanges)
                _objectModifier.Apply();
        }

        private bool TryGetSignature(IDataObject obj, out string sign)
        {
            sign = string.Empty;

            if (obj != null && obj.Attributes != null &&
                obj.Attributes.TryGetValue("reg_number", out var n) &&
                obj.Attributes.TryGetValue("in_date", out var d) && d is DateTime dt)
            {
                string rawNum = n?.ToString() ?? string.Empty;

                if (rawNum.Contains("{") || rawNum.Contains("}")) return false;

                string num = rawNum.Split('/')[0].Replace("№", "").Trim();
                if (string.IsNullOrEmpty(num)) return false;

                sign = $"{num}_{dt:yyyyMMdd}";
                return true;
            }
            return false;
        }
    }
}