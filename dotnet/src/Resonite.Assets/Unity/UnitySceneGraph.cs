using System.Globalization;
using System.Text.RegularExpressions;

namespace Resonite.Assets.Unity;

/// <summary>Where an object was defined (asset, fileID) and the prefab instances it came by, outermost first.</summary>
public sealed record UnityOrigin(string AssetPath, long FileId, IReadOnlyList<long> InstanceChain);

/// <summary>A component or GameObject with every instance level's overrides applied and references resolved.</summary>
public sealed record UnitySceneComponent(long Address, int ClassId, string TypeName, UnityYamlNode Fields, UnityOrigin Origin);

/// <summary>A model asset object by fileID, holding what is parented onto it while model objects are not read.</summary>
public sealed record UnityModelObjectReference(long Instance, string ModelGuid, long FileId);

public sealed record UnityOverride(UnityReference Target, string PropertyPath, string Value, UnityReference? ObjectReference);

/// <summary>A prefab instance of a model: where it hangs and its unapplied overrides onto the model's objects.</summary>
public sealed record UnityModelInstance(
    long Address,
    string ModelGuid,
    string? ModelPath,
    long? Parent,
    UnityModelObjectReference? ParentInModel,
    IReadOnlyList<UnityOverride> Overrides,
    IReadOnlyList<long> RemovedObjects,
    UnityOrigin Origin);

/// <summary>An override whose target or property path is gone, skipped as the editor does and listed to be seen.</summary>
public sealed record UnityStaleOverride(long Instance, UnityOverride Override, string Reason);

public sealed record UnityUnresolvedInstance(long Instance, string? SourceGuid, string? SourcePath, string Reason);

public sealed class UnitySceneObject
{
    public required long Address { get; init; }
    public required string Name { get; init; }
    public required bool Active { get; init; }
    public required string Layer { get; init; }
    public required string Tag { get; init; }
    public long? Parent { get; internal set; }
    public UnityModelObjectReference? ParentInModel { get; internal set; }
    public List<long> Children { get; } = [];
    public UnitySceneComponent? Transform { get; internal set; }
    public List<UnitySceneComponent> Components { get; } = [];
    public required UnitySceneComponent GameObject { get; init; }
}

/// <summary>A scene or prefab hierarchy as the editor shows it, prefab instances expanded, in Unity's space.</summary>
public sealed class UnitySceneGraph
{
    public const int GameObjectClass = 1;
    public const int PrefabInstanceClass = 1001;
    public const int SceneRootsClass = 1660057539;
    private const long NestedAddressMask = long.MaxValue;
    private static readonly string[] TransformTypes = ["Transform", "RectTransform"];
    /// <summary>Unity before 2018.3 named the prefab fields differently, and the editor renames them on upgrade.</summary>
    private static readonly (string Legacy, string Current)[] LegacyFieldNames =
    [
        ("m_PrefabParentObject", "m_CorrespondingSourceObject"),
        ("m_PrefabInternal", "m_PrefabInstance"),
        ("m_ParentPrefab", "m_SourcePrefab"),
    ];
    private static readonly Regex ArrayElement = new(@"^data\[([0-9]+)\]$", RegexOptions.CultureInvariant);
    private static readonly Regex ManagedReference = new(@"^managedReferences\[(-?[0-9]+)\]\.(.+)$", RegexOptions.CultureInvariant);

    /// <summary>The largest array an override may index or size, so a crafted file cannot force a huge allocation.</summary>
    public const int MaximumArrayLength = 1 << 24;

    public string AssetPath { get; }
    public IReadOnlyDictionary<long, UnitySceneObject> Objects { get; }
    public IReadOnlyList<long> Roots { get; }
    /// <summary>Documents that belong to no GameObject: scene settings, scriptable objects, SceneRoots.</summary>
    public IReadOnlyList<UnitySceneComponent> OtherDocuments { get; }
    public IReadOnlyList<UnityModelInstance> ModelInstances { get; }
    /// <summary>Components added onto an object of a model, which the library cannot place on a node yet.</summary>
    public IReadOnlyList<(UnityModelObjectReference Owner, UnitySceneComponent Component)> ComponentsOnModelObjects { get; }
    public IReadOnlyList<UnityStaleOverride> StaleOverrides { get; }
    public IReadOnlyList<UnityUnresolvedInstance> Unresolved { get; }

    private UnitySceneGraph(string assetPath, Expansion expansion)
    {
        AssetPath = assetPath;
        Dictionary<long, UnitySceneObject> objects = [];
        List<UnitySceneComponent> others = [];
        List<(UnityModelObjectReference, UnitySceneComponent)> onModels = [];
        Dictionary<long, Document> byAddress = expansion.Documents.ToDictionary(document => document.Address);
        foreach (Document document in expansion.Documents.Where(document => document.ClassId == GameObjectClass))
        {
            objects[document.Address] = new UnitySceneObject
            {
                Address = document.Address,
                Name = document.Fields["m_Name"]?.Text ?? string.Empty,
                Active = (document.Fields["m_IsActive"]?.Text ?? "1") == "1",
                Layer = document.Fields["m_Layer"]?.Text ?? "0",
                Tag = document.Fields["m_TagString"]?.Text ?? "Untagged",
                GameObject = document.Component(),
            };
        }
        Dictionary<long, List<UnitySceneComponent>> owned = [];
        foreach (Document document in expansion.Documents.Where(document => document.ClassId != GameObjectClass))
        {
            UnityReference? owner = UnityReference.From(document.Fields["m_GameObject"]);
            if (owner is null || owner.IsNull)
            {
                others.Add(document.Component());
                continue;
            }
            if (objects.ContainsKey(owner.FileId))
            {
                if (!owned.TryGetValue(owner.FileId, out List<UnitySceneComponent>? list))
                    owned[owner.FileId] = list = [];
                list.Add(document.Component());
            }
            else if (expansion.ModelObjects.TryGetValue(owner.FileId, out UnityModelObjectReference? modelObject))
            {
                onModels.Add((modelObject, document.Component()));
            }
            else
            {
                others.Add(document.Component());
            }
        }
        foreach (UnitySceneObject sceneObject in objects.Values)
        {
            List<UnitySceneComponent> components = owned.GetValueOrDefault(sceneObject.Address) ?? [];
            IEnumerable<long> listed = sceneObject.GameObject.Fields["m_Component"] is UnityYamlSequence sequence
                ? sequence.Items.Select(item => UnityReference.From(item["component"])?.FileId ?? 0)
                : [];
            List<long> order = [.. listed];
            sceneObject.Components.AddRange(components.OrderBy(component => order.IndexOf(component.Address) is int index && index >= 0 ? index : int.MaxValue));
            sceneObject.Transform = sceneObject.Components.FirstOrDefault(component => TransformTypes.Contains(component.TypeName));
        }
        Dictionary<long, long> ownerOfTransform = objects.Values.Where(sceneObject => sceneObject.Transform is not null)
            .ToDictionary(sceneObject => sceneObject.Transform!.Address, sceneObject => sceneObject.Address);
        List<long> roots = [];
        foreach (UnitySceneObject sceneObject in objects.Values)
        {
            long father = UnityReference.From(sceneObject.Transform?.Fields["m_Father"])?.FileId ?? 0;
            if (father == 0)
                roots.Add(sceneObject.Address);
            else if (ownerOfTransform.TryGetValue(father, out long parent))
                sceneObject.Parent = parent;
            else if (expansion.ModelObjects.TryGetValue(father, out UnityModelObjectReference? modelObject))
                sceneObject.ParentInModel = modelObject;
            else
                roots.Add(sceneObject.Address);
        }
        foreach (UnitySceneObject parent in objects.Values)
        {
            List<long> listed = parent.Transform?.Fields["m_Children"] is UnityYamlSequence children
                ? [.. children.Items.Select(item => UnityReference.From(item)?.FileId ?? 0).Where(ownerOfTransform.ContainsKey).Select(address => ownerOfTransform[address])]
                : [];
            List<long> actual = [.. objects.Values.Where(child => child.Parent == parent.Address).Select(child => child.Address)];
            parent.Children.AddRange(listed.Where(actual.Contains).Distinct());
            parent.Children.AddRange(actual.Where(child => !parent.Children.Contains(child)));
        }
        Objects = objects;
        Roots = OrderRoots(roots, others, ownerOfTransform);
        OtherDocuments = others;
        ModelInstances = expansion.ModelInstances;
        ComponentsOnModelObjects = onModels;
        StaleOverrides = expansion.Stale;
        Unresolved = expansion.Unresolved;
    }

    /// <summary>A scene listing its roots (SceneRoots, Unity 2022.2 and later) keeps that order, others the file's.</summary>
    private static List<long> OrderRoots(List<long> roots, List<UnitySceneComponent> others, Dictionary<long, long> ownerOfTransform)
    {
        UnitySceneComponent? sceneRoots = others.FirstOrDefault(document => document.ClassId == SceneRootsClass);
        if (sceneRoots?.Fields["m_Roots"] is not UnityYamlSequence listed)
            return roots;
        List<long> order = [.. listed.Items.Select(item => UnityReference.From(item)?.FileId ?? 0)
            .Where(ownerOfTransform.ContainsKey).Select(address => ownerOfTransform[address])];
        return [.. order.Where(roots.Contains), .. roots.Where(root => !order.Contains(root))];
    }

    public static UnitySceneGraph Resolve(UnityProject project, string guid)
    {
        string path = project.PathOf(guid) ?? throw new InvalidDataException($"The project has no asset with the GUID {guid}.");
        return new UnitySceneGraph(path, new Resolver(project).Expand(guid, []));
    }

    public static UnitySceneGraph ResolvePath(UnityProject project, string assetPath) =>
        Resolve(project, project.GuidAt(assetPath) ?? throw new InvalidDataException($"The project has no asset at '{assetPath}'."));

    /// <summary>The address Unity gives an object of a prefab instance inside the file that holds the instance.</summary>
    public static long NestedAddress(long instance, long sourceFileId) => (instance ^ sourceFileId) & NestedAddressMask;

    private sealed class Document(long address, int classId, string typeName, UnityYamlNode fields, UnityOrigin origin)
    {
        public long Address { get; } = address;
        public int ClassId { get; } = classId;
        public string TypeName { get; } = typeName;
        public UnityYamlNode Fields { get; set; } = fields;
        public UnityOrigin Origin { get; } = origin;

        public UnitySceneComponent Component() => new(Address, ClassId, TypeName, Fields, Origin);
    }

    private sealed class Expansion
    {
        public List<Document> Documents { get; } = [];
        public Dictionary<long, UnityModelObjectReference> ModelObjects { get; } = [];
        public List<UnityModelInstance> ModelInstances { get; } = [];
        public List<UnityStaleOverride> Stale { get; } = [];
        public List<UnityUnresolvedInstance> Unresolved { get; } = [];
    }

    private sealed class Resolver(UnityProject project)
    {
        private readonly Dictionary<string, Expansion> expanded = new(StringComparer.Ordinal);

        public Expansion Expand(string guid, List<string> chain)
        {
            if (expanded.TryGetValue(guid, out Expansion? cached))
                return cached;
            string assetPath = project.PathOf(guid) ?? guid;
            if (chain.Contains(guid))
                throw new InvalidDataException($"{assetPath}: the prefab instantiates itself through {string.Join(" -> ", chain.Select(item => project.PathOf(item) ?? item))}.");
            UnityFile file = project.ReadFile(guid);
            Expansion result = new();
            List<UnityDocument> instances = [];
            Dictionary<long, long> aliases = [];
            Dictionary<long, string?> sourceOfInstance = [];

            foreach (UnityDocument document in file.Documents)
            {
                if (IsPrefabInstance(document))
                {
                    instances.Add(document);
                    sourceOfInstance[document.FileId] = SourceReference(document.Fields)?.Guid;
                }
            }
            // A stripped stand-in is the source object at its instance's nested address, where references resolve.
            foreach (UnityDocument document in file.Documents.Where(document => document.Stripped))
            {
                UnityReference? source = UnityReference.From(Field(document.Fields, "m_CorrespondingSourceObject"));
                UnityReference? instance = UnityReference.From(Field(document.Fields, "m_PrefabInstance"));
                if (source is null || instance is null || instance.IsNull)
                    throw new InvalidDataException($"{assetPath}: the stripped document {document.FileId} names no source object or no prefab instance.");
                long address = NestedAddress(instance.FileId, source.FileId);
                aliases[document.FileId] = address;
                string? sourceGuid = source.Guid ?? sourceOfInstance.GetValueOrDefault(instance.FileId);
                if (sourceGuid is not null && project.IsModel(sourceGuid))
                    result.ModelObjects[address] = new UnityModelObjectReference(instance.FileId, sourceGuid, source.FileId);
            }
            long Own(long fileId) => aliases.TryGetValue(fileId, out long address) ? address : fileId;

            foreach (UnityDocument document in file.Documents)
            {
                if (document.Stripped || IsPrefabInstance(document) || IsOwnPrefabDocument(document))
                    continue;
                result.Documents.Add(new Document(document.FileId, document.ClassId, document.TypeName,
                    Remap(Renamed(document.Fields), Own), new UnityOrigin(assetPath, document.FileId, [])));
            }

            List<string> innerChain = [.. chain, guid];
            foreach (UnityDocument instance in instances)
                Adopt(result, instance, assetPath, innerChain, Own);
            expanded[guid] = result;
            return result;
        }

        private static bool IsPrefabInstance(UnityDocument document) =>
            document.ClassId == PrefabInstanceClass && !IsOwnPrefabDocument(document);

        /// <summary>Files before 2018.3 hold a class 1001 document for the prefab itself (m_IsPrefabParent: 1).</summary>
        private static bool IsOwnPrefabDocument(UnityDocument document) =>
            document.ClassId == PrefabInstanceClass && document.Fields["m_IsPrefabParent"]?.Text == "1";

        private static UnityReference? SourceReference(UnityYamlNode fields) => UnityReference.From(Field(fields, "m_SourcePrefab"));

        private static UnityYamlNode? Field(UnityYamlNode fields, string name)
        {
            UnityYamlNode? value = fields[name];
            if (value is not null)
                return value;
            foreach ((string legacy, string current) in LegacyFieldNames)
            {
                if (current == name)
                    return fields[legacy];
            }
            return null;
        }

        private static UnityYamlNode Renamed(UnityYamlNode fields)
        {
            if (fields is not UnityYamlMapping mapping || !mapping.Entries.Any(entry => LegacyFieldNames.Any(pair => pair.Legacy == entry.Key)))
                return fields;
            return new UnityYamlMapping([.. mapping.Entries.Select(entry =>
                new KeyValuePair<string, UnityYamlNode>(LegacyFieldNames.FirstOrDefault(pair => pair.Legacy == entry.Key).Current ?? entry.Key, entry.Value))]);
        }

        private void Adopt(Expansion result, UnityDocument instance, string assetPath, List<string> chain, Func<long, long> own)
        {
            UnityYamlNode modification = Field(instance.Fields, "m_Modification") ?? UnityYamlScalar.Empty;
            UnityReference? source = SourceReference(instance.Fields);
            long parentTransform = own(UnityReference.From(modification["m_TransformParent"])?.FileId ?? 0);
            List<UnityOverride> overrides = Overrides(modification, own);
            if (source?.Guid is not string sourceGuid)
            {
                result.Unresolved.Add(new UnityUnresolvedInstance(instance.FileId, null, null, "the instance names no source prefab"));
                return;
            }
            string? sourcePath = project.PathOf(sourceGuid);
            if (sourcePath is null)
            {
                result.Unresolved.Add(new UnityUnresolvedInstance(instance.FileId, sourceGuid, null, "the source's GUID is not in the project"));
                return;
            }
            if (project.IsModel(sourceGuid))
            {
                long? parent = parentTransform == 0 ? null : parentTransform;
                result.ModelInstances.Add(new UnityModelInstance(instance.FileId, sourceGuid, sourcePath, parent,
                    result.ModelObjects.GetValueOrDefault(parentTransform), overrides,
                    [.. References(modification["m_RemovedGameObjects"]).Concat(References(modification["m_RemovedComponents"])).Select(reference => reference.FileId)],
                    new UnityOrigin(assetPath, instance.FileId, [])));
                return;
            }
            Expansion inner;
            try
            {
                inner = Expand(sourceGuid, chain);
            }
            catch (InvalidDataException error) when (!error.Message.Contains("instantiates itself", StringComparison.Ordinal))
            {
                result.Unresolved.Add(new UnityUnresolvedInstance(instance.FileId, sourceGuid, sourcePath, error.Message));
                return;
            }
            long Nested(long fileId) => fileId == 0 ? 0 : NestedAddress(instance.FileId, fileId);
            Dictionary<long, Document> adopted = [];
            HashSet<long> taken = [.. result.Documents.Select(document => document.Address)];
            foreach (Document document in inner.Documents)
            {
                long address = Nested(document.Address);
                if (!taken.Add(address))
                    throw new InvalidDataException($"{assetPath}: the object {document.Address} of instance {instance.FileId} lands on the address {address}, which another object holds.");
                UnityYamlNode fields = Remap(document.Fields, Nested);
                Document copy = new(address, document.ClassId, document.TypeName, fields,
                    document.Origin with { InstanceChain = [instance.FileId, .. document.Origin.InstanceChain] });
                adopted[address] = copy;
            }
            // The source's own roots hang from the transform the instance names.
            foreach (Document document in adopted.Values.Where(document => TransformTypes.Contains(document.TypeName)))
            {
                if ((UnityReference.From(document.Fields["m_Father"])?.FileId ?? 0) == 0 && parentTransform != 0)
                    document.Fields = SetPath(document.Fields, [("key", "m_Father")], new UnityYamlMapping([new("fileID", new UnityYamlScalar(parentTransform.ToString(CultureInfo.InvariantCulture)))])).Fields;
            }
            foreach ((long address, UnityModelObjectReference modelObject) in inner.ModelObjects)
                result.ModelObjects[Nested(address)] = modelObject with { Instance = Nested(modelObject.Instance) };
            foreach (UnityModelInstance model in inner.ModelInstances)
            {
                result.ModelInstances.Add(model with
                {
                    Address = Nested(model.Address),
                    Parent = model.Parent is long parent ? Nested(parent) : (parentTransform == 0 ? null : parentTransform),
                    ParentInModel = model.ParentInModel is { } inModel ? inModel with { Instance = Nested(inModel.Instance) } : null,
                    Origin = model.Origin with { InstanceChain = [instance.FileId, .. model.Origin.InstanceChain] },
                });
            }
            result.Stale.AddRange(inner.Stale.Select(stale => stale with { Instance = Nested(stale.Instance) }));
            result.Unresolved.AddRange(inner.Unresolved.Select(unresolved => unresolved with { Instance = Nested(unresolved.Instance) }));

            foreach (UnityOverride change in overrides)
            {
                if (change.Target.Guid is not null && change.Target.Guid != sourceGuid)
                {
                    result.Stale.Add(new UnityStaleOverride(instance.FileId, change, "the target is in another asset than the instance's source"));
                    continue;
                }
                long target = Nested(change.Target.FileId);
                if (!adopted.TryGetValue(target, out Document? document))
                {
                    if (inner.ModelObjects.ContainsKey(change.Target.FileId))
                        result.Stale.Add(new UnityStaleOverride(instance.FileId, change, "the target is an object of a model, which is not read yet"));
                    else
                        result.Stale.Add(new UnityStaleOverride(instance.FileId, change, "the source has no object with the target's fileID"));
                    continue;
                }
                if (PastArrayBound(change))
                {
                    result.Stale.Add(new UnityStaleOverride(instance.FileId, change, $"the property path indexes or sizes an array past {MaximumArrayLength.ToString(CultureInfo.InvariantCulture)} items"));
                    continue;
                }
                (UnityYamlNode fields, bool applied) = Apply(document.Fields, change);
                if (applied)
                    document.Fields = fields;
                else
                    result.Stale.Add(new UnityStaleOverride(instance.FileId, change, "the property path leads nowhere in the target's fields"));
            }

            HashSet<long> removed = [];
            foreach (UnityReference reference in References(modification["m_RemovedComponents"]))
                removed.Add(Nested(reference.FileId));
            foreach (UnityReference reference in References(modification["m_RemovedGameObjects"]))
                RemoveObject(adopted, Nested(reference.FileId), removed);
            result.Documents.AddRange(adopted.Values.Where(document => !removed.Contains(document.Address)));
        }

        /// <summary>A removed GameObject takes its components and every object under its transform with it.</summary>
        private static void RemoveObject(Dictionary<long, Document> documents, long gameObject, HashSet<long> removed)
        {
            if (!removed.Add(gameObject))
                return;
            List<Document> components = [.. documents.Values.Where(document => UnityReference.From(document.Fields["m_GameObject"])?.FileId == gameObject)];
            foreach (Document component in components)
            {
                removed.Add(component.Address);
                if (!TransformTypes.Contains(component.TypeName))
                    continue;
                foreach (Document child in documents.Values.Where(document => TransformTypes.Contains(document.TypeName)
                             && UnityReference.From(document.Fields["m_Father"])?.FileId == component.Address).ToList())
                {
                    if (UnityReference.From(child.Fields["m_GameObject"]) is { } owner)
                        RemoveObject(documents, owner.FileId, removed);
                }
            }
        }

        private static IEnumerable<UnityReference> References(UnityYamlNode? list) =>
            list is UnityYamlSequence sequence ? sequence.Items.Select(UnityReference.From).OfType<UnityReference>().Where(reference => !reference.IsNull) : [];

        private static List<UnityOverride> Overrides(UnityYamlNode modification, Func<long, long> own)
        {
            List<UnityOverride> overrides = [];
            if (modification["m_Modifications"] is not UnityYamlSequence list)
                return overrides;
            foreach (UnityYamlNode item in list.Items)
            {
                UnityReference? target = UnityReference.From(item["target"]);
                if (target is null)
                    continue;
                UnityReference? objectReference = UnityReference.From(item["objectReference"]);
                if (objectReference is { IsLocal: true, IsNull: false })
                    objectReference = objectReference with { FileId = own(objectReference.FileId) };
                overrides.Add(new UnityOverride(target, item["propertyPath"]?.Text ?? string.Empty, item["value"]?.Text ?? string.Empty, objectReference));
            }
            return overrides;
        }

        /// <summary>Rewrites local references to the resolved graph's addresses, leaving references into other assets.</summary>
        private static UnityYamlNode Remap(UnityYamlNode node, Func<long, long> address) => node switch
        {
            UnityYamlMapping mapping when IsLocalReference(mapping, out long fileId) && fileId != 0 =>
                new UnityYamlMapping([.. mapping.Entries.Select(entry => entry.Key == "fileID"
                    ? new KeyValuePair<string, UnityYamlNode>("fileID", new UnityYamlScalar(address(fileId).ToString(CultureInfo.InvariantCulture)))
                    : entry)]),
            UnityYamlMapping mapping => new UnityYamlMapping([.. mapping.Entries.Select(entry => new KeyValuePair<string, UnityYamlNode>(entry.Key, Remap(entry.Value, address)))]),
            UnityYamlSequence sequence => new UnityYamlSequence([.. sequence.Items.Select(item => Remap(item, address))]),
            _ => node,
        };

        private static bool IsLocalReference(UnityYamlMapping mapping, out long fileId)
        {
            fileId = 0;
            if (mapping.Get("fileID")?.Text is not string text || !long.TryParse(text, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out fileId))
                return false;
            return string.IsNullOrEmpty(mapping.Get("guid")?.Text) && mapping.Entries.All(entry => entry.Key is "fileID" or "guid" or "type");
        }

        private static bool PastArrayBound(UnityOverride change)
        {
            Match managed = ManagedReference.Match(change.PropertyPath);
            List<(string Kind, string Argument)> steps = Steps(managed.Success ? managed.Groups[2].Value : change.PropertyPath);
            foreach ((string kind, string argument) in steps)
            {
                if (kind == "index" && !(int.TryParse(argument, NumberStyles.None, CultureInfo.InvariantCulture, out int index) && index < MaximumArrayLength))
                    return true;
            }
            // A size that is not a count at all leads nowhere, and is reported so by Apply.
            return steps is [.., ("size", _)] && IsDigits(change.Value)
                && !(int.TryParse(change.Value, NumberStyles.None, CultureInfo.InvariantCulture, out int size) && size <= MaximumArrayLength);
        }

        private static bool IsDigits(string text) => text.Length > 0 && text.All(char.IsAsciiDigit);

        /// <summary>Writes an override into a copy of the fields, as a reference when the field takes one, else as text.</summary>
        private static (UnityYamlNode Fields, bool Applied) Apply(UnityYamlNode fields, UnityOverride change)
        {
            string path = change.PropertyPath;
            List<(string Kind, string Argument)> prefix = [];
            Match managed = ManagedReference.Match(path);
            if (managed.Success)
            {
                if (fields["references"]?["RefIds"] is not UnityYamlSequence references)
                    return (fields, false);
                int index = references.Items.ToList().FindIndex(entry => entry["rid"]?.Text == managed.Groups[1].Value);
                if (index < 0)
                    return (fields, false);
                prefix = [("key", "references"), ("key", "RefIds"), ("index", index.ToString(CultureInfo.InvariantCulture)), ("key", "data")];
                path = managed.Groups[2].Value;
            }
            List<(string Kind, string Argument)> steps = [.. prefix, .. Steps(path)];
            UnityYamlNode? existing = Get(fields, steps);
            bool reference = existing is UnityYamlMapping held ? held.Get("fileID") is not null
                : change.ObjectReference is { IsNull: false };
            UnityYamlNode value = reference ? ReferenceNode(change.ObjectReference) : new UnityYamlScalar(change.Value);
            return SetPath(fields, steps, value);
        }

        private static UnityYamlNode ReferenceNode(UnityReference? reference)
        {
            if (reference is null || reference.IsNull)
                return new UnityYamlMapping([new("fileID", new UnityYamlScalar("0"))]);
            List<KeyValuePair<string, UnityYamlNode>> entries = [new("fileID", new UnityYamlScalar(reference.FileId.ToString(CultureInfo.InvariantCulture)))];
            if (reference.Guid is not null)
            {
                entries.Add(new("guid", new UnityYamlScalar(reference.Guid)));
                entries.Add(new("type", new UnityYamlScalar((reference.Type ?? 0).ToString(CultureInfo.InvariantCulture))));
            }
            return new UnityYamlMapping(entries);
        }

        /// <summary>A property path as steps: ("key", name), ("index", n) for `Array.data[n]`, ("size", "") for size.</summary>
        private static List<(string Kind, string Argument)> Steps(string path)
        {
            string[] parts = path.Split('.');
            List<(string, string)> steps = [];
            for (int position = 0; position < parts.Length; position++)
            {
                if (parts[position] == "Array" && position + 1 < parts.Length)
                {
                    Match element = ArrayElement.Match(parts[position + 1]);
                    if (element.Success)
                    {
                        steps.Add(("index", element.Groups[1].Value));
                        position++;
                        continue;
                    }
                    if (parts[position + 1] == "size")
                    {
                        steps.Add(("size", string.Empty));
                        position++;
                        continue;
                    }
                }
                steps.Add(("key", parts[position]));
            }
            return steps;
        }

        private static UnityYamlNode? Get(UnityYamlNode? node, List<(string Kind, string Argument)> steps)
        {
            foreach ((string kind, string argument) in steps)
            {
                node = (kind, node) switch
                {
                    ("key", UnityYamlMapping mapping) => mapping.Get(argument),
                    ("index", UnityYamlSequence sequence) when int.Parse(argument, CultureInfo.InvariantCulture) < sequence.Items.Count => sequence.Items[int.Parse(argument, CultureInfo.InvariantCulture)],
                    _ => null,
                };
                if (node is null)
                    return null;
            }
            return node;
        }

        /// <summary>The tree with the value written at the path, or (tree, false) past a value of the wrong kind.</summary>
        public static (UnityYamlNode Fields, bool Applied) SetPath(UnityYamlNode node, List<(string Kind, string Argument)> steps, UnityYamlNode value)
        {
            if (steps.Count == 0)
                return (value, true);
            (string kind, string argument) = steps[0];
            List<(string, string)> rest = steps[1..];
            bool empty = node is UnityYamlScalar { Value.Length: 0 };
            if (kind == "size")
            {
                if (rest.Count > 0 || !int.TryParse(value.Text, NumberStyles.None, CultureInfo.InvariantCulture, out int size))
                    return (node, false);
                if (node is not UnityYamlSequence sequence)
                    return empty ? (new UnityYamlSequence([.. Enumerable.Repeat((UnityYamlNode)UnityYamlScalar.Empty, size)]), true) : (node, false);
                List<UnityYamlNode> items = [.. sequence.Items.Take(size)];
                while (items.Count < size)
                    items.Add(UnityYamlScalar.Empty);
                return (new UnityYamlSequence(items), true);
            }
            if (kind == "index")
            {
                if (node is not UnityYamlSequence && !empty)
                    return (node, false);
                int index = int.Parse(argument, CultureInfo.InvariantCulture);
                List<UnityYamlNode> items = node is UnityYamlSequence sequence ? [.. sequence.Items] : [];
                while (items.Count <= index)
                    items.Add(UnityYamlScalar.Empty);
                (UnityYamlNode child, bool applied) = SetPath(items[index], rest, value);
                if (!applied)
                    return (node, false);
                items[index] = child;
                return (new UnityYamlSequence(items), true);
            }
            if (node is not UnityYamlMapping && !empty)
                return (node, false);
            List<KeyValuePair<string, UnityYamlNode>> entries = node is UnityYamlMapping mapping ? [.. mapping.Entries] : [];
            int position = entries.FindIndex(entry => entry.Key == argument);
            UnityYamlNode current = position >= 0 ? entries[position].Value : UnityYamlScalar.Empty;
            (UnityYamlNode written, bool ok) = SetPath(current, rest, value);
            if (!ok)
                return (node, false);
            if (position >= 0)
                entries[position] = new(argument, written);
            else
                entries.Add(new(argument, written));
            return (new UnityYamlMapping(entries), true);
        }
    }
}
