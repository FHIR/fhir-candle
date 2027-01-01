// <copyright file="FhirStore.cs" company="Microsoft Corporation">
//     Copyright (c) Microsoft Corporation. All rights reserved.
//     Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// </copyright>

using FhirCandle.Search;
using FhirCandle.Models;
using FhirCandle.Operations;
using FhirCandle.Strict;
using FhirCandle.Subscriptions;
using FhirCandle.Utils;
using Hl7.Fhir.ElementModel;
using Hl7.Fhir.FhirPath;
using Hl7.Fhir.Model;
using Hl7.Fhir.Rest;
using Hl7.Fhir.Support;
using Hl7.FhirPath;
using Hl7.FhirPath.Expressions;
using Microsoft.Extensions.Primitives;
using System.Net;
using System.Collections;
using System.Collections.Concurrent;
using System.Runtime.ExceptionServices;
using System.Text.RegularExpressions;
using static FhirCandle.Search.SearchDefinitions;
using FhirCandle.Serialization;
using FhirCandle.Interactions;
using FhirCandle.Compartments;
using FhirCandle.Extensions;
using Hl7.Fhir.Utility;
using SearchParameterHandling = FhirCandle.Client.CandleClientSettings.SearchParameterHandling;

namespace FhirCandle.Storage;

/// <summary>A FHIR store.</summary>
public partial class VersionedFhirStore : IFhirStore
{
    /// <summary>True if this has disposed, false if not.</summary>
    private bool _hasDisposed;

    /// <summary>Occurs when On Instance Created.</summary>
    public event EventHandler<StoreInstanceEventArgs>? OnInstanceCreated;

    /// <summary>Occurs when On Instance Updated.</summary>
    public event EventHandler<StoreInstanceEventArgs>? OnInstanceUpdated;

    /// <summary>Occurs when On Instance Deleted.</summary>
    public event EventHandler<StoreInstanceEventArgs>? OnInstanceDeleted;

    /// <summary>Occurs when a Subscription or SubscriptionTopic resource has changed.</summary>
    public event EventHandler<SubscriptionChangedEventArgs>? OnSubscriptionsChanged;

    /// <summary>Occurs when On Changed.</summary>
    public event EventHandler<SubscriptionSendEventArgs>? OnSubscriptionSendEvent;

    /// <summary>Occurs when a received subscription has changed.</summary>
    public event EventHandler<ReceivedSubscriptionChangedEventArgs>? OnReceivedSubscriptionChanged;

    /// <summary>Occurs when On Changed.</summary>
    public event EventHandler<ReceivedSubscriptionEventArgs>? OnReceivedSubscriptionEvent;

    /// <summary>The compiler.</summary>
    private static FhirPathCompiler _compiler = null!;

    /// <summary>
    /// FHIR id datatype regex per the spec (R4/R4B/R5 datatypes.html#id):
    /// <c>[A-Za-z0-9\-\.]{1,64}</c>. Used by strict-mode pre-checks on POST/PUT
    /// to reject ill-formed resource ids with <see cref="StrictRuleCode.ResourceIdRegex"/>.
    /// </summary>
    private static readonly Regex _fhirIdRegex = new("^[A-Za-z0-9\\-\\.]{1,64}$", RegexOptions.Compiled);

    /// <summary>The store.</summary>
    private Dictionary<string, IVersionedResourceStore> _store = [];

    /// <summary>The search tester.</summary>
    private SearchTester _searchTester;

    /// <summary>Gets the supported resources.</summary>
    public IEnumerable<string> SupportedResources => _store.Keys.ToArray();

    /// <summary>(Immutable) The cache of compiled search parameter extraction functions.</summary>
    private readonly ConcurrentDictionary<string, CompiledExpression> _compiledSearchParameters = [];

    /// <summary>
    /// A dictionary that holds the parsed compartments.
    /// </summary>
    private readonly Dictionary<string, ParsedCompartment> _compartments = [];

    /// <summary>The sp lock object.</summary>
#if NET9_0_OR_GREATER
    private Lock _spLockObject = new();
#else
    private object _spLockObject = new();
#endif


    /// <summary>The subscription topic converter.</summary>
    internal readonly static TopicConverter _topicConverter = new();

    /// <summary>The subscription converter.</summary>
    internal SubscriptionConverter _subscriptionConverter = null!;

    /// <summary>(Immutable) The topics, by id.</summary>
    internal readonly ConcurrentDictionary<string, ParsedSubscriptionTopic> _topics = [];

    /// <summary>(Immutable) The subscriptions, by id.</summary>
    internal readonly ConcurrentDictionary<string, ParsedSubscription> _subscriptions = [];

    /// <summary>The configuration.</summary>
    private TenantConfiguration _config = null!;

    /// <summary>True if capabilities are stale.</summary>
    private bool _capabilitiesAreStale = true;

    /// <summary>(Immutable) Identifier for the capability statement.</summary>
    private const string _capabilityStatementId = "metadata";

    /// <summary>The operations supported by this server, by name.</summary>
    private readonly Dictionary<string, IFhirOperation> _operations = [];

    /// <summary>The loaded hooks.</summary>
    private readonly Dictionary<string, string> _hookNamesById = [];

    /// <summary>The system hooks.</summary>
    private readonly Dictionary<string, Dictionary<Common.StoreInteractionCodes, IFhirInteractionHook[]>> _hooksByInteractionByResource = [];

    /// <summary>The loaded directives.</summary>
    private readonly HashSet<string> _loadedDirectives = [];

    /// <summary>List of ids of the loaded packages.</summary>
    private readonly HashSet<string> _loadedPackageIds = [];

    /// <summary>The loaded supplements.</summary>
    private readonly HashSet<string> _loadedSupplements = [];

    /// <summary>Values that represent load state codes.</summary>
    private enum LoadStateCodes
    {
        None,
        Read,
        Process,
    }

    /// <summary>True while the store is loading initial content.</summary>
    private LoadStateCodes _loadState = LoadStateCodes.None;

    /// <summary>Items to reprocess after a load completes.</summary>
    private Dictionary<string, List<object>>? _loadReprocess = null;

    /// <summary>Number of maximum resources.</summary>
    private int _maxResourceCount = 0;

    private readonly object _writeGate = new();
    private readonly LinkedList<(string Type, string Id)> _liveOrder = [];
    private readonly Dictionary<(string Type, string Id), LinkedListNode<(string Type, string Id)>> _liveNodes = [];
    private sealed class MutationBatch(long sequence)
    {
        internal long Sequence { get; } = sequence;
        internal bool HandedOff { get; set; }
        internal ExceptionDispatchInfo? Failure { get; set; }
    }

    private readonly record struct Publication(MutationBatch Batch, string Kind, Action Publish, bool Diagnostic);
    private readonly Queue<Publication> _publications = [];
    private MutationBatch? _activeBatch;
    private long _mutationSequence;
    private List<Action>? _pendingDiagnostics;
    private int _publishingThread;
    private int _mutationDepth;
    private int _loadingThread;

    /// <summary>The received notifications.</summary>
    private readonly Dictionary<string, List<ParsedSubscriptionStatus>> _receivedNotifications = [];
    private readonly object _receiptGate = new();
    private bool _receiptsStopped;

    /// <summary>(Immutable) The received notification window ticks.</summary>
    private static readonly long _receivedNotificationWindowTicks = TimeSpan.FromMinutes(10).Ticks;

    /// <summary>True if this store has protected content.</summary>
    private bool _hasProtected = false;
    private bool _hasGeneratedCache;

    /// <summary>List of identifiers for the protected.</summary>
    private readonly HashSet<string> _protectedResources = [];

    /// <summary>Receipt maintenance starts with the first receipt, regardless of resource capacity.</summary>
    private ITimer? _receiptTimer;

    /// <summary>The terminology.</summary>
    private readonly StoreTerminologyService _terminology = new();

    // TODO: finish implementing paging...
    //private record class PagedSearchContext
    //{
    //    public required Guid Id { get; init; }
    //    public required FhirRequestContext Ctx { get; init; }
    //    public required int Offset { get; init; }
    //}

    //private const int _pagedSearchCacheSize = 5;
    //private PagedSearchContext?[] _pagedSearches = new PagedSearchContext?[] { null, null, null, null, null };
    //private int _pagedSearchIndex = -1;

    /// <summary>
    /// Initializes a new instance of the <see cref="VersionedFhirStore"/> class.
    /// </summary>
    public VersionedFhirStore()
        : this(TimeProvider.System)
    {
    }

    /// <summary>Creates a store with a tenant-owned UTC clock and expiration timer.</summary>
    /// <param name="clock">The UTC clock used for subscription lifecycle decisions.</param>
    public VersionedFhirStore(TimeProvider clock)
    {
        _clock = clock ?? throw new ArgumentNullException(nameof(clock));
        _subscriptionTimer = clock.CreateTimer(ExpireSubscriptions, null, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
        _searchTester = new() { FhirStore = this, };
    }

    /// <summary>Gets a list of the loaded package directives.</summary>
    public HashSet<string> LoadedPackageDirectives => _loadedDirectives;

    /// <summary>Gets a list of identifiers of the loaded packages.</summary>
    public HashSet<string> LoadedPackageIds => _loadedPackageIds;

    /// <summary>Gets the loaded supplements.</summary>
    public HashSet<string> LoadedSupplements => _loadedSupplements;

    /// <summary>Initializes this object.</summary>
    /// <exception cref="ArgumentNullException">Thrown when one or more required arguments are null.</exception>
    /// <param name="config">The configuration.</param>
    public void Init(TenantConfiguration config)
    {
        if (config is null)
        {
            throw new ArgumentNullException(nameof(config));
        }

        if (string.IsNullOrEmpty(config.ControllerName))
        {
            throw new ArgumentNullException(nameof(config.ControllerName));
        }

        if (string.IsNullOrEmpty(config.BaseUrl))
        {
            throw new ArgumentNullException(nameof(config.BaseUrl));
        }

        // Compose --strict policy into the per-feature flags BEFORE assignment so
        // every store-creation path (CLI-launched, programmatic, test) gets the
        // same authoritative composition. Idempotent.
        config.ResolveStrict();

        _config = config;
        _maxResourceCount = config.MaxResourceCount;
        _hasProtected = config.ProtectLoadedContent;
        //_baseUri = new Uri(config.ControllerName);

        if (_subscriptionConverter is null)
        {
            _subscriptionConverter = new(config.MaxSubscriptionExpirationMinutes, _clock);
        }

        SymbolTable st = new SymbolTable().AddStandardFP().AddFhirExtensions();
        _compiler = new(st);

        Type rsType = typeof(ResourceStore<>);

        // traverse known resource types to create individual resource stores
        foreach ((string tn, Type t) in ModelInfo.FhirTypeToCsType)
        {
            // skip non-resources
            if (!ModelInfo.IsKnownResource(tn))
            {
                continue;
            }

            // skip resources we do not store (per spec)
            switch (tn)
            {
                case "Parameters":
                case "OperationOutcome":
                case "SubscriptionStatus":
                    continue;
            }

            Type[] tArgs = [t];

            IVersionedResourceStore? irs = (IVersionedResourceStore?)Activator.CreateInstance(
                rsType.MakeGenericType(tArgs),
                this,
                _searchTester,
                _topicConverter,
                _subscriptionConverter);

            if (irs is not null)
            {
                _store.Add(tn, irs);
            }
        }

        // create executable versions of known search parameters
        foreach (SearchParamDefinition spDefinition in ModelInfo.SearchParameters)
        {
            if (spDefinition.Resource is not null)
            {
                if (_store.TryGetValue(spDefinition.Resource, out IVersionedResourceStore? rs))
                {
                    rs.SetExecutableSearchParameter(spDefinition);
                }
            }
        }

        // traverse compartment definitions
        foreach (CompartmentDefinition cd in CoreCompartmentSource.GetCompartments())
        {
            _ = RegisterCompartmentDefinition(cd);
        }

        // check for a load directory
        if ((config.LoadDirectory is not null) && _loadedSupplements.Add(config.LoadDirectory.FullName))
        {
            _loadingThread = Environment.CurrentManagedThreadId;
            _loadReprocess = new();
            _loadState = LoadStateCodes.Read;

            foreach (FileInfo file in config.LoadDirectory.GetFiles("*.*", SearchOption.AllDirectories))
            {
                Resource? r = null;
                bool success;

                switch (file.Extension.ToLowerInvariant())
                {
                    case ".json":
                        {
                            HttpStatusCode sc = SerializationUtils.TryDeserializeFhir(
                                File.ReadAllText(file.FullName),
                                "application/fhir+json",
                                out r,
                                out _,
                                _loadState == LoadStateCodes.Read);

                            success = sc.IsSuccessful() && (r is not null);
                        }
                        break;

                    case ".xml":
                        {
                            HttpStatusCode sc = SerializationUtils.TryDeserializeFhir(
                                File.ReadAllText(file.FullName),
                                "application/fhir+xml",
                                out r,
                                out _,
                                _loadState == LoadStateCodes.Read);

                            success = sc.IsSuccessful() && (r is not null);
                        }
                        break;

                    default:
                        continue;
                }

                // if we have a resource, process it
                if (success)
                {
                    // check to see if this is a bundle so that process it instead of storing it
                    if ((r is Bundle bundle) &&
                        ((bundle.Type == Bundle.BundleType.Batch) ||
                         (bundle.Type == Bundle.BundleType.Transaction)))
                    {
                        success = DoProcessBundle(
                            new FhirRequestContext()
                            {
                                TenantName = _config.ControllerName,
                                Store = this,
                                HttpMethod = "POST",
                                Url = _config.BaseUrl + "/Bundle",
                                UrlPath = "/Bundle",
                                Authorization = null,
                                Interaction = Common.StoreInteractionCodes.SystemBundle,
                                SourceObject = bundle,
                            },
                            bundle,
                            out FhirResponseContext response);
                    }
                    else
                    {
                        // do an update/create
                        success = TryInstanceUpdate(r, out _, out _);
                    }
                }

                Console.WriteLine(success
                    ? $"{config.ControllerName} <<<      loaded: {file.FullName}"
                    : $"{config.ControllerName} <<< load FAILED: {file.FullName}");
            }

            _loadState = LoadStateCodes.Process;

            // reload any subscriptions in case they loaded before topics
            if (_loadReprocess.Any())
            {
                foreach ((string key, List<object> list) in _loadReprocess)
                {
                    switch (key)
                    {
                        case "Subscription":
                            {
                                foreach (object sub in list)
                                {
                                    _ = StoreProcessSubscription((ParsedSubscription)sub);
                                }
                            }
                            break;
                    }
                }
            }

            _loadState = LoadStateCodes.None;
            _loadReprocess = null;
        }

        GC.Collect(GC.MaxGeneration, GCCollectionMode.Aggressive, true, true);
        GC.WaitForPendingFinalizers();
        GC.Collect(GC.MaxGeneration, GCCollectionMode.Aggressive, true, true);

        CheckLoadedOperations();
        DiscoverInteractionHooks();

        // generate our initial capability statement
        _ = generateCapabilities(new FhirRequestContext(this, "GET", _config.BaseUrl + "/metadata"));

    }

    /// <summary>Check loaded operations.</summary>
    private void CheckLoadedOperations()
    {
        // load operations for this fhir version
        IEnumerable<Type> operationTypes = System.Reflection.Assembly.GetExecutingAssembly().GetTypes()
            .Where(t => t.GetInterfaces().Contains(typeof(IFhirOperation)));

        foreach (Type opType in operationTypes)
        {
            IFhirOperation? fhirOp = (IFhirOperation?)Activator.CreateInstance(opType);

            if ((fhirOp is null) ||
                (!fhirOp.CanonicalByFhirVersion.ContainsKey(_config.FhirVersion)))
            {
                continue;
            }

            if ((!string.IsNullOrEmpty(fhirOp.RequiresPackage)) &&
                (!_loadedDirectives.Contains(fhirOp.RequiresPackage)) &&
                (!_loadedPackageIds.Contains(fhirOp.RequiresPackage)))
            {
                continue;
            }

            if (_operations.TryAdd(fhirOp.OperationName, fhirOp))
            {
                _capabilitiesAreStale = true;
                try
                {
                    Hl7.Fhir.Model.OperationDefinition? opDef = fhirOp.GetDefinition(_config.FhirVersion);

                    if (opDef is not null)
                    {
                        // Self-registration of operation definitions: this is an internal
                        // POST during startup; we deliberately want to preserve the
                        // OperationDefinition.id we computed (so subsequent CapabilityStatement
                        // generation can reference it by stable id). With M2's HTTP-method
                        // gating, POST would otherwise discard the supplied id — so pass
                        // forceAllowExistingId: true.
                        _ = InstanceCreate(
                            new FhirRequestContext(this, "POST", "OperationDefinition", opDef),
                            out _,
                            forceAllowExistingId: true);
                    }
                }
                catch (Exception ex)
                {
                    Console.WriteLine($"Error loading operation definition {fhirOp.OperationName}: {ex.Message}");
                }
            }
        }
    }

    /// <summary>Discover interaction hooks.</summary>
    private void DiscoverInteractionHooks()
    {
        // load hooks for this fhir version
        IEnumerable<Type> hookTypes = System.Reflection.Assembly.GetExecutingAssembly().GetTypes()
            .Where(t => t.GetInterfaces().Contains(typeof(IFhirInteractionHook)));

        foreach (Type hookType in hookTypes)
        {
            IFhirInteractionHook? hook = (IFhirInteractionHook?)Activator.CreateInstance(hookType);

            // skip if not supported by this fhir version
            if ((hook is null) ||
                ((hook.SupportedFhirVersions.Count != 0) && !hook.SupportedFhirVersions.Contains(_config.FhirVersion)))
            {
                continue;
            }

            // skip if this requires a package that is not loaded
            if ((!string.IsNullOrEmpty(hook.RequiresPackage)) &&
                (!_loadedDirectives.Contains(hook.RequiresPackage)) &&
                (!_loadedPackageIds.Contains(hook.RequiresPackage)))
            {
                continue;
            }

            // skip if we already have this hook
            if (_hookNamesById.ContainsKey(hook.Id))
            {
                continue;
            }

            // determine where this hook belongs
            foreach ((string resource, HashSet<Common.StoreInteractionCodes> interactions) in hook.InteractionsByResource)
            {
                Dictionary<Common.StoreInteractionCodes, IFhirInteractionHook[]>? hbr;

                if (string.IsNullOrEmpty(resource) ||
                    resource.Equals("*", StringComparison.Ordinal) ||
                    resource.Equals("Resource", StringComparison.Ordinal))
                {
                    // add to all resources - use VersionedFhirStore
                    foreach (string resourceType in _store.Keys)
                    {
                        if (!_hooksByInteractionByResource.TryGetValue(resourceType, out hbr))
                        {
                            hbr = [];
                            _hooksByInteractionByResource.Add(resourceType, hbr);
                        }

                        foreach (Common.StoreInteractionCodes interaction in interactions)
                        {
                            if (!hbr.TryGetValue(interaction, out IFhirInteractionHook[]? hooks))
                            {
                                hooks = [];
                            }

                            hbr[interaction] = hooks.Append(hook).ToArray();
                        }
                    }

                    continue;
                }

                // add to a single resource - use ResourceStore
                if (!_hooksByInteractionByResource.TryGetValue(resource, out hbr))
                {
                    hbr = [];
                    _hooksByInteractionByResource.Add(resource, hbr);
                }

                foreach (Common.StoreInteractionCodes interaction in interactions)
                {
                    if (!hbr.TryGetValue(interaction, out IFhirInteractionHook[]? hooks))
                    {
                        hooks = [];
                    }

                    hbr[interaction] = hooks.Append(hook).ToArray();
                }
            }

            // log we loaded this hook
            _hookNamesById.Add(hook.Id, hook.Name);
        }
    }

    /// <summary>
    /// Resets the FHIR store by removing all resources from each resource store.
    /// </summary>
    /// <param name="keepConformance">
    /// If set to <c>true</c>, conformance resources (such as CapabilityStatement, StructureDefinition, etc.) are retained; 
    /// otherwise, all non-protected resources are removed.
    /// </param>
    public void ResetStore(bool keepConformance)
    {
        // iterate over the resource stores
        foreach (IVersionedResourceStore rs in _store.Values)
        {
            // skip conformance resources if we are keeping them
            if (keepConformance && rs.ResourcesAreConformance)
            {
                continue;
            }

            // iterate over the resources in the store
            foreach (string resourceId in ((IReadOnlyDictionary<string, Resource>)rs).Keys)
            {
                // The typed delete checks the full protected identity under the tenant gate.
                _ = rs.InstanceDelete(resourceId, _protectedResources);
            }
        }
    }

    /// <summary>Loads a package.</summary>
    /// <param name="directive">         The directive.</param>
    /// <param name="directory">         Pathname of the directory.</param>
    /// <param name="packageSupplements">The package supplements.</param>
    /// <param name="includeExamples">    True to include, false to exclude the examples.</param>
    public void LoadPackage(
        string directive,
        string directory,
        string packageSupplements,
        bool includeExamples)
    {
        _loadingThread = Environment.CurrentManagedThreadId;
        _loadReprocess = [];
        _loadState = LoadStateCodes.Read;

        bool success;

        DirectoryInfo di;

        string fhirVersionSuffix = "." + _config.FhirVersion.ToRLiteral().ToLowerInvariant();

        if ((!string.IsNullOrEmpty(directive)) &&
            (!string.IsNullOrEmpty(directory)))
        {
            _loadedDirectives.Add(directive);

            string packageId = directive.Split('#', '@').First();
            _ = _loadedPackageIds.Add(packageId);
            if (packageId.EndsWith(fhirVersionSuffix))
            {
                _ = _loadedPackageIds.Add(packageId[..^(fhirVersionSuffix.Length)]);
            }

            Console.WriteLine($"Store[{_config.ControllerName}] loading {directive}");

            di = new(directory);
            string libDir = string.Empty;

            // look for a package.json so we can determine examples
            foreach (FileInfo file in di.GetFiles("package.json", SearchOption.AllDirectories))
            {
                try
                {
                    FhirNpmPackageDetails details = FhirNpmPackageDetails.Load(file.FullName);

                    if (details.Directories?.ContainsKey("lib") ?? false)
                    {
                        libDir = details.Directories["lib"];
                    }
                }
                catch (Exception ex)
                {
                    Console.WriteLine($"Store[{_config.ControllerName}]:{directive} <<< {ex.Message}");
                }
            }

            FileInfo[] files;
            if (!includeExamples)
            {
                if (!string.IsNullOrEmpty(libDir) && Directory.Exists(Path.Combine(directory, libDir)))
                {
                    di = new(Path.Combine(directory, libDir));
                    files = di.GetFiles("*.*", SearchOption.TopDirectoryOnly);
                }
                else if (directory.EndsWith(libDir))
                {
                    files = di.GetFiles("*.*", SearchOption.TopDirectoryOnly);
                }
                else
                {
                    files = di.GetFiles("*.*", SearchOption.AllDirectories);
                }
            }
            else
            {
                files = di.GetFiles("*.*", SearchOption.AllDirectories);
            }

            // traverse all files
            foreach (FileInfo file in files)
            {
                switch (file.Name)
                {
                    // skip
                    case ".index.json":
                    case "package.json":
                        continue;

                    // process normally
                    default:
                        if (file.Name.EndsWith(".openapi.json") ||
                            file.Name.EndsWith(".schema.json"))
                        {
                            continue;
                        }
                        break;
                }

                switch (file.Extension.ToLowerInvariant())
                {
                    case ".json":
                        {
                            success = TryInstanceUpdate(
                                File.ReadAllText(file.FullName),
                                "application/fhir+json",
                                out _,
                                out _);
                        }
                        break;

                    case ".xml":
                        {
                            success = TryInstanceUpdate(
                                File.ReadAllText(file.FullName),
                                "application/fhir+xml",
                                out _,
                                out _);
                        }
                        break;

                    default:
                        continue;
                }

                Console.WriteLine(success
                    ? $"{_config.ControllerName}:{directive} <<<      loaded: {file.FullName}"
                    : $"{_config.ControllerName}:{directive} <<< load FAILED: {file.FullName}");
            }
        }

        if ((!string.IsNullOrEmpty(packageSupplements)) &&
            Directory.Exists(packageSupplements) &&
            (!_loadedSupplements.Contains(packageSupplements)))
        {
            Console.WriteLine($"Store[{_config.ControllerName}] loading contents from {packageSupplements}");
            _loadedSupplements.Add(packageSupplements);
            di = new(packageSupplements);

            foreach (FileInfo file in di.GetFiles("*.*", SearchOption.AllDirectories))
            {
                switch (file.Extension.ToLowerInvariant())
                {
                    case ".json":
                        {
                            success = TryInstanceUpdate(
                                File.ReadAllText(file.FullName),
                                "application/fhir+json",
                                out _,
                                out _);
                        }
                        break;

                    case ".xml":
                        {
                            success = TryInstanceUpdate(
                                File.ReadAllText(file.FullName),
                                "application/fhir+xml",
                                out _,
                                out _);
                        }
                        break;

                    default:
                        continue;
                }

                Console.WriteLine(success
                    ? $"{_config.ControllerName}:{directive} <<<      loaded: {file.FullName}"
                    : $"{_config.ControllerName}:{directive} <<< load FAILED: {file.FullName}");
            }
        }

        _loadState = LoadStateCodes.Process;

        // reload any subscriptions in case they loaded before topics
        if (_loadReprocess.Any())
        {
            foreach ((string key, List<object> list) in _loadReprocess)
            {
                switch (key)
                {
                    case "Subscription":
                        {
                            foreach (object sub in list)
                            {
                                _ = StoreProcessSubscription((ParsedSubscription)sub);
                            }
                        }
                        break;
                }
            }
        }

        GC.Collect(GC.MaxGeneration, GCCollectionMode.Aggressive, true, true);
        GC.WaitForPendingFinalizers();
        GC.Collect(GC.MaxGeneration, GCCollectionMode.Aggressive, true, true);

        CheckLoadedOperations();
        DiscoverInteractionHooks();

        _loadState = LoadStateCodes.None;
        _loadReprocess = null;
    }

    /// <summary>Gets the configuration.</summary>
    public TenantConfiguration Config => _config;

    /// <summary>Gets the terminology service for this store.</summary>
    public StoreTerminologyService Terminology => _terminology;

    /// <summary>Supports resource.</summary>
    /// <param name="resourceName">Name of the resource.</param>
    /// <returns>True if it succeeds, false if it fails.</returns>
    public bool SupportsResource(string resourceName) => _store.ContainsKey(resourceName);

    /// <summary>
    /// Determines whether a type-level operation can be invoked on a resource type: either the
    /// type has a REST store, or the operation is defined for every resource type (type level
    /// allowed and no resource restriction, e.g. $validate) and the type is a concrete FHIR
    /// resource type of this version. Other interactions on store-less types remain unsupported.
    /// </summary>
    /// <param name="resourceName"> Name of the resource type.</param>
    /// <param name="operationName">Name of the operation, including the leading '$'.</param>
    /// <returns>True if the type-level operation can be dispatched.</returns>
    public bool SupportsTypeOperation(string resourceName, string operationName) =>
        _store.ContainsKey(resourceName) || IsAnyTypeOperation(resourceName, operationName);

    /// <summary>Query if an operation applies to any concrete resource type (see <see cref="SupportsTypeOperation"/>).</summary>
    private bool IsAnyTypeOperation(string resourceName, string operationName)
    {
        if (string.IsNullOrEmpty(resourceName) ||
            string.IsNullOrEmpty(operationName) ||
            !_operations.TryGetValue(operationName, out IFhirOperation? op) ||
            !op.AllowResourceLevel ||
            (op.SupportedResources.Count != 0))
        {
            return false;
        }

        return ModelInfo.IsKnownResource(resourceName) &&
            (ModelInfo.GetTypeForFhirType(resourceName) is Type t) &&
            !t.IsAbstract;
    }

    public bool TryGetResourceInfo(object resource, out string resourceName, out string id)
    {
        if (resource is not Resource r)
        {
            resourceName = string.Empty;
            id = string.Empty;
            return false;
        }

        resourceName = r.TypeName;
        id = r.Id!;
        return true;
    }

    /// <summary>
    /// Gets an enumerable collection that contains the keys in the read-only dictionary.
    /// </summary>
    IEnumerable<string> IReadOnlyDictionary<string, IResourceStore>.Keys => _store.Keys;

    /// <summary>
    /// Gets an enumerable collection that contains the values in the read-only dictionary.
    /// </summary>
    IEnumerable<IResourceStore> IReadOnlyDictionary<string, IResourceStore>.Values => _store.Values;

    /// <summary>Gets the number of elements in the collection.</summary>
    int IReadOnlyCollection<KeyValuePair<string, IResourceStore>>.Count => _store.Count;

    /// <summary>Gets the current topics.</summary>
    public IEnumerable<ParsedSubscriptionTopic> CurrentTopics => _topics.Values;

    /// <summary>Gets the current subscriptions.</summary>
    public IEnumerable<ParsedSubscription> CurrentSubscriptions => SubscriptionSnapshots();

    /// <summary>Gets the received notifications.</summary>
    public IReadOnlyDictionary<string, IReadOnlyList<ParsedSubscriptionStatus>> ReceivedNotifications
    {
        get
        {
            lock (_receiptGate)
            {
                long cutoff = _clock.GetUtcNow().UtcTicks - _receivedNotificationWindowTicks;
                Dictionary<string, IReadOnlyList<ParsedSubscriptionStatus>> snapshot = [];
                foreach ((string id, List<ParsedSubscriptionStatus> entries) in _receivedNotifications)
                {
                    ParsedSubscriptionStatus[] fresh = entries.Where(n => n.ProcessedDateTime.UtcTicks > cutoff).ToArray();
                    if (fresh.Length != 0)
                    {
                        snapshot.Add(id, Array.AsReadOnly(fresh));
                    }
                }
                return snapshot.AsReadOnly();
            }
        }
    }

    /// <summary>Gets the element that has the specified key in the read-only dictionary.</summary>
    /// <param name="key">The key to locate.</param>
    /// <returns>The element that has the specified key in the read-only dictionary.</returns>
    IResourceStore IReadOnlyDictionary<string, IResourceStore>.this[string key] => _store[key];

    /// <summary>
    /// Determines whether the read-only dictionary contains an element that has the specified key.
    /// </summary>
    /// <param name="key">The key to locate.</param>
    /// <returns>
    /// <see langword="true" /> if the read-only dictionary contains an element that has the
    /// specified key; otherwise, <see langword="false" />.
    /// </returns>
    bool IReadOnlyDictionary<string, IResourceStore>.ContainsKey(string key) => _store.ContainsKey(key);

    /// <summary>Gets the value that is associated with the specified key.</summary>
    /// <param name="key">  The key to locate.</param>
    /// <param name="value">[out] When this method returns, the value associated with the specified
    ///  key, if the key is found; otherwise, the default value for the type of the <paramref name="value" />
    ///  parameter. This parameter is passed uninitialized.</param>
    /// <returns>
    /// <see langword="true" /> if the object that implements the <see cref="T:System.Collections.Generic.IReadOnlyDictionary`2" />
    /// interface contains an element that has the specified key; otherwise, <see langword="false" />.
    /// </returns>
    bool IReadOnlyDictionary<string, IResourceStore>.TryGetValue(string key, out IResourceStore value)
    {
        bool result = _store.TryGetValue(key, out IVersionedResourceStore? rStore);
        value = rStore ?? null!;
        return result;
    }

    /// <summary>Returns an enumerator that iterates through the collection.</summary>
    /// <returns>An enumerator that can be used to iterate through the collection.</returns>
    IEnumerator<KeyValuePair<string, IResourceStore>> IEnumerable<KeyValuePair<string, IResourceStore>>.GetEnumerator() =>
        _store.Select(kvp => new KeyValuePair<string, IResourceStore>(kvp.Key, kvp.Value)).GetEnumerator();

    /// <summary>Returns an enumerator that iterates through a collection.</summary>
    /// <returns>
    /// An <see cref="T:System.Collections.IEnumerator" /> object that can be used to iterate through
    /// the collection.
    /// </returns>
    IEnumerator IEnumerable.GetEnumerator() =>
        _store.Select(kvp => new KeyValuePair<string, IResourceStore>(kvp.Key, kvp.Value)).GetEnumerator();

    /// <summary>Gets a compiled search parameter expression.</summary>
    /// <param name="resourceType">Type of the resource.</param>
    /// <param name="name">        The sp name/code/id.</param>
    /// <param name="expression">  The FHIRPath expression.</param>
    /// <returns>The compiled.</returns>
    public CompiledExpression GetCompiledSearchParameter(string resourceType, string name, string expression)
    {
        string c = resourceType + "." + name;

        lock (_spLockObject)
        {
            if (_compiledSearchParameters.TryGetValue(c, out CompiledExpression? ce))
            {
                return ce;
            }

            ce = _compiler.Compile(expression);
            _ = _compiledSearchParameters.TryAdd(c, ce);

            return ce;
        }
    }

    internal readonly struct MutationScope : IDisposable
    {
        private readonly VersionedFhirStore _owner;
        private readonly int _pendingAtEntry;

        internal MutationScope(VersionedFhirStore owner)
        {
            _owner = owner;
            Monitor.Enter(owner._writeGate);
            _pendingAtEntry = owner._publications.Count;
            if (owner._mutationDepth++ == 0)
            {
                owner._activeBatch = new(++owner._mutationSequence);
            }
        }

        public void Dispose() => _owner.EndMutation(_pendingAtEntry);
    }

    internal MutationScope BeginMutation() => new(this);

    internal void AfterMutation(string kind, Action action, bool diagnostic = false)
    {
        if (Monitor.IsEntered(_writeGate))
        {
            _publications.Enqueue(new(_activeBatch!, kind, action, diagnostic));
        }
        else if (diagnostic)
        {
            WriteDiagnostic(action);
        }
        else
        {
            action();
        }
    }

    // A nested victim delete contributes to the inserting mutation's batch. A callback
    // may reenter synchronously; other writers can commit while publication is blocked.
    private void EndMutation(int pendingAtEntry)
    {
        try
        {
            // Typed and lifecycle locks have been released; the tenant gate still
            // excludes replacements until the normal delete has reconciled the victim.
            if (_mutationDepth == 1 && _maxResourceCount > 0 && _liveOrder.Count > _maxResourceCount)
            {
                (string type, string id) = _liveOrder.First!.Value;
                _store[type].InstanceDelete(id, _protectedResources);
            }
        }
        finally
        {
            UnlockAndPublish(pendingAtEntry);
        }
    }

    private void UnlockAndPublish(int pendingAtEntry)
    {
        int thread = Environment.CurrentManagedThreadId;
        bool outerPublisher = _publishingThread == 0;
        if (--_mutationDepth != 0)
        {
            Monitor.Exit(_writeGate);
            return;
        }
        MutationBatch batch = _activeBatch!;
        _activeBatch = null;
        if (_publications.Count == pendingAtEntry || (!outerPublisher && _publishingThread != thread))
        {
            batch.HandedOff = !outerPublisher && _publishingThread != thread;
            Monitor.Exit(_writeGate);
            return;
        }
        _publishingThread = thread;
        while (_publications.TryDequeue(out Publication work))
        {
            // A slow diagnostic sink must not block later resource or delivery events.
            if (work.Diagnostic)
            {
                (_pendingDiagnostics ??= []).Add(work.Publish);
                continue;
            }
            Monitor.Exit(_writeGate);
            try
            {
                work.Publish();
            }
            catch (Exception ex)
            {
                // The publisher (possibly in a reentrant drain) alone writes failures.
                // A handed-off batch has no synchronous caller left to notify.
                if (work.Batch.HandedOff)
                {
                    string report = $"publication_failed batch={work.Batch.Sequence} event={work.Kind}";
                    (_pendingDiagnostics ??= []).Add(() => _subscriptionDiagnosticWriter(report));
                }
                else
                {
                    work.Batch.Failure ??= ExceptionDispatchInfo.Capture(ex);
                }
            }
            finally
            {
                Monitor.Enter(_writeGate);
            }
        }
        List<Action>? diagnostics = null;
        if (outerPublisher)
        {
            _publishingThread = 0;
            diagnostics = _pendingDiagnostics;
            _pendingDiagnostics = null;
        }
        Monitor.Exit(_writeGate);
        if (diagnostics is not null)
        {
            foreach (Action write in diagnostics)
            {
                WriteDiagnostic(write);
            }
        }
        batch.Failure?.Throw();
    }

    private static void WriteDiagnostic(Action write)
    {
        try
        {
            write();
        }
        catch (Exception)
        {
            // Diagnostics are best effort. Never replace a callback failure or skip later reports.
        }
    }

    internal bool IsProtected(string type, string id, bool generatedCache = false) =>
        _protectedResources.Contains(type + "/" + id) ||
        (_hasGeneratedCache && !generatedCache && type == "CapabilityStatement" && id == _capabilityStatementId);

    internal void RecordUpsert(string type, string id, bool inserted, bool generatedCache = false)
    {
        if (generatedCache)
        {
            _hasGeneratedCache = true;
            RecordRemoval(type, id);
            return;
        }
        if (inserted && _hasProtected && _loadState != LoadStateCodes.None &&
            _loadingThread == Environment.CurrentManagedThreadId)
        {
            _protectedResources.Add(type + "/" + id);
            RecordRemoval(type, id);
            return;
        }
        if (!inserted || _maxResourceCount <= 0)
        {
            return;
        }
        _liveNodes.Add((type, id), _liveOrder.AddLast((type, id)));
    }

    internal void RecordRemoval(string type, string id)
    {
        if (_liveNodes.Remove((type, id), out LinkedListNode<(string Type, string Id)>? node))
        {
            _liveOrder.Remove(node);
        }
    }

    /// <summary>Check received notification usage.</summary>
    private void CheckReceivedNotificationUsage(object? state)
    {
        List<(string Id, int Count)> changed = [];
        lock (_receiptGate)
        {
            if (_receiptsStopped)
            {
                return;
            }
            long cutoff = _clock.GetUtcNow().UtcTicks - _receivedNotificationWindowTicks;
            foreach ((string id, List<ParsedSubscriptionStatus> entries) in _receivedNotifications)
            {
                if (entries.RemoveAll(n => n.ProcessedDateTime.UtcTicks <= cutoff) != 0)
                {
                    changed.Add((id, entries.Count));
                    if (entries.Count == 0)
                    {
                        _receivedNotifications.Remove(id);
                    }
                }
            }
        }
        foreach ((string id, int count) in changed)
        {
            RegisterReceivedSubscriptionChanged(id, count, count == 0);
        }
    }

    /// <summary>Attempts to resolve an ITypedElement from the given string.</summary>
    /// <param name="uri">     URI of the resource.</param>
    /// <param name="resource">[out] The resource.</param>
    /// <returns>True if it succeeds, false if it fails.</returns>
    public bool TryResolve(string uri, out PocoNode? resource)
    {
        string[] components = uri.Split('/');

        if (components.Length < 2)
        {
            resource = null;
            return false;
        }

        string resourceType = components[^2];
        string id = components[^1];

        if (!_store.TryGetValue(resourceType, out IVersionedResourceStore? rs))
        {
            resource = null;
            return false;
        }

        Resource? resolved = rs.InstanceRead(id);

        if (resolved is null)
        {
            resource = null;
            return false;
        }

        resource = resolved.ToPocoNode();
        return true;
    }


    /// <summary>Attempts to resolve an ITypedElement from the given string.</summary>
    /// <param name="uri">     URI of the resource.</param>
    /// <param name="resource">[out] The resource.</param>
    /// <returns>True if it succeeds, false if it fails.</returns>
    public bool TryResolveAsResource(string uri, out Resource? resource)
    {
        resource = ResolveLiteralCandidate(uri)?.Body;
        return resource is not null;
    }

    private SearchPageSelector.Candidate? ResolveLiteralCandidate(string uri)
    {
        if (string.IsNullOrEmpty(uri))
        {
            return null;
        }

        string[] components = uri.Split('/');

        if (components.Length < 2)
        {
            return null;
        }

        string resourceType = components[^2];
        string id = components[^1];

        if (!_store.TryGetValue(resourceType, out IVersionedResourceStore? rs) || rs.InstanceRead(id) is not Resource resource)
        {
            return null;
        }

        return new SearchPageSelector.Candidate(new(resourceType, id), resource);
    }

    /// <summary>Resolves the given URI into a resource.</summary>
    /// <exception cref="ArgumentException">Thrown when one or more arguments have unsupported or
    ///  illegal values.</exception>
    /// <param name="uri">URI of the resource.</param>
    public PocoNode Resolve(string uri)
    {
        string[] components = uri.Split('/');

        // TODO: handle contained resources
        // TODO: handle bundle-local references

        if (components.Length < 2)
        {
            return null!;
            //throw new ArgumentException("Invalid URI", nameof(uri));
        }

        string resourceType = components[^2];
        string id = components[^1];

        if (!_store.TryGetValue(resourceType, out IVersionedResourceStore? rs))
        {
            return null!;
            //throw new ArgumentException("Invalid URI - unsupported resource type", nameof(uri));
        }

        return rs.InstanceRead(id)?.ToPocoNode() ?? null!;
    }


    /// <summary>Performs the interaction specified in the request.</summary>
    /// <param name="ctx">            The request context.</param>
    /// <param name="response">       [out] The response data.</param>
    /// <param name="serializeReturn">(Optional) True to serialize return.</param>
    /// <param name="forceAllowExistingId">(Optional) True to override configuration and force existing IDs to be used, useful for transaction processing.</param>
    /// <returns>True if it succeeds, false if it fails.</returns>
    public bool PerformInteraction(
        FhirRequestContext ctx,
        out FhirResponseContext response,
        bool serializeReturn = true,
        bool forceAllowExistingId = false)
    {
        switch (ctx.Interaction)
        {
            case Common.StoreInteractionCodes.InstanceDelete:
                {
                    return serializeReturn
                        ? InstanceDelete(ctx, out response)
                        : DoInstanceDelete(ctx, out response);
                }

            case Common.StoreInteractionCodes.InstanceOperation:
                {
                    return serializeReturn
                        ? InstanceOperation(ctx, out response)
                        : DoInstanceOperation(ctx, out response);
                }

            case Common.StoreInteractionCodes.InstanceRead:
                {
                    return serializeReturn
                        ? InstanceRead(ctx, out response)
                        : DoInstanceRead(ctx, out response);
                }

            case Common.StoreInteractionCodes.InstanceUpdate:
            case Common.StoreInteractionCodes.InstanceUpdateConditional:
                {
                    if (serializeReturn || (ctx.SourceObject is null) || (ctx.SourceObject is not Resource r))
                    {
                        return InstanceUpdate(ctx, out response);
                    }

                    return DoInstanceUpdate(ctx, r, out response);
                }

            case Common.StoreInteractionCodes.TypeCreate:
            case Common.StoreInteractionCodes.TypeCreateConditional:
                {
                    if (serializeReturn || (ctx.SourceObject is null) || (ctx.SourceObject is not Resource r))
                    {
                        return InstanceCreate(ctx, out response, forceAllowExistingId);
                    }

                    return DoInstanceCreate(ctx, r, out response, forceAllowExistingId);
                }

            case Common.StoreInteractionCodes.TypeDeleteConditional:
            case Common.StoreInteractionCodes.TypeDeleteConditionalSingle:
            case Common.StoreInteractionCodes.TypeDeleteConditionalMultiple:
                {
                    return serializeReturn
                        ? TypeDelete(ctx, out response)
                        : DoTypeDelete(ctx, out response);
                }

            case Common.StoreInteractionCodes.TypeOperation:
                {
                    return serializeReturn
                        ? TypeOperation(ctx, out response)
                        : DoTypeOperation(ctx, out response);
                }

            case Common.StoreInteractionCodes.TypeSearch:
                {
                    return serializeReturn
                        ? TypeSearch(ctx, out response)
                        : DoTypeSearch(ctx, out response);
                }

            case Common.StoreInteractionCodes.SystemCapabilities:
                {
                    return serializeReturn
                        ? GetMetadata(ctx, out response)
                        : DoGetMetadata(ctx, out response);
                }

            case Common.StoreInteractionCodes.SystemBundle:
                {
                    if (serializeReturn || (ctx.SourceObject is null) || (ctx.SourceObject is not Bundle b))
                    {
                        return ProcessBundle(ctx, out response);
                    }

                    return DoProcessBundle(ctx, b, out response);
                }

            case Common.StoreInteractionCodes.SystemDeleteConditional:
                {
                    return serializeReturn
                        ? SystemDelete(ctx, out response)
                        : DoSystemDelete(ctx, out response);
                }

            case Common.StoreInteractionCodes.SystemOperation:
                {
                    return serializeReturn
                        ? SystemOperation(ctx, out response)
                        : DoSystemOperation(ctx, out response);
                }

            case Common.StoreInteractionCodes.SystemSearch:
                {
                    return serializeReturn
                        ? SystemSearch(ctx, out response)
                        : DoSystemSearch(ctx, out response);
                }

            // case Common.StoreInteractionCodes.CompartmentSearch:
            // case Common.StoreInteractionCodes.CompartmentTypeSearch:
            // case Common.StoreInteractionCodes.InstanceDeleteHistory:
            // case Common.StoreInteractionCodes.InstanceDeleteVersion:
            // case Common.StoreInteractionCodes.InstancePatch:
            // case Common.StoreInteractionCodes.InstancePatchConditional:
            // case Common.StoreInteractionCodes.InstanceReadHistory:
            // case Common.StoreInteractionCodes.InstanceReadVersion:
            // case Common.StoreInteractionCodes.TypeHistory:
            // case Common.StoreInteractionCodes.SystemHistory:
            default:
                response = new()
                {
                    Outcome = SerializationUtils.BuildOutcomeForRequest(
                        HttpStatusCode.NotImplemented,
                        $"Interaction not implemented: {ctx.Interaction}",
                        OperationOutcome.IssueType.NotSupported),
                    StatusCode = HttpStatusCode.NotImplemented,
                };
                return false;
        }
    }

    /// <summary>Gets the hooks.</summary>
    /// <param name="resourceType">Type of the resource.</param>
    /// <param name="interaction"> The interaction.</param>
    /// <returns>An array of i FHIR interaction hook.</returns>
    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]
    private IFhirInteractionHook[] GetHooks(string? resourceType, Common.StoreInteractionCodes interaction)
    {
        if (string.IsNullOrEmpty(resourceType))
        {
            return [];
        }

        if (!_hooksByInteractionByResource.TryGetValue(resourceType, out Dictionary<Common.StoreInteractionCodes, IFhirInteractionHook[]>? hooksByInteraction))
        {
            return [];
        }

        if (!hooksByInteraction.TryGetValue(interaction, out IFhirInteractionHook[]? hooks))
        {
            return [];
        }

        return hooks;
    }

    /// <summary>Gets the hooks.</summary>
    /// <param name="resourceType">Type of the resource.</param>
    /// <param name="interactions">The interactions.</param>
    /// <returns>An array of i FHIR interaction hook.</returns>
    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]
    private IFhirInteractionHook[] GetHooks(string resourceType, IEnumerable<Common.StoreInteractionCodes> interactions)
    {
        if (!_hooksByInteractionByResource.TryGetValue(resourceType, out Dictionary<Common.StoreInteractionCodes, IFhirInteractionHook[]>? hooksByInteraction))
        {
            return [];
        }

        List<IFhirInteractionHook> collector = [];

        foreach (Common.StoreInteractionCodes interaction in interactions)
        {
            if (!hooksByInteraction.TryGetValue(interaction, out IFhirInteractionHook[]? hooks))
            {
                continue;
            }

            collector.AddRange(hooks);
        }

        return collector.ToArray();
    }

    /// <summary>Instance create.</summary>
    /// <param name="ctx">     The request context.</param>
    /// <param name="response">[out] The response data.</param>
    /// <param name="forceAllowExistingId">[optional] override configuration to force allowance of existing ids, useful in bundle processing</param>
    /// <returns>True if it succeeds, false if it fails.</returns>
    public bool InstanceCreate(
        FhirRequestContext ctx,
        out FhirResponseContext response,
        bool forceAllowExistingId = false)
    {
        Resource? r;

        if (ctx.SourceObject is Resource resource)
        {
            r = resource;
        }
        else
        {
            HttpStatusCode sc = SerializationUtils.TryDeserializeFhir(
                ctx.SourceContent,
                ctx.SourceFormat,
                out r,
                out string exMessage);

            if ((!sc.IsSuccessful()) || (r is null))
            {
                OperationOutcome outcome = SerializationUtils.BuildOutcomeForRequest(
                    sc,
                    $"Failed to deserialize resource, format: {ctx.SourceFormat}, error: {exMessage}",
                    OperationOutcome.IssueType.Structure);

                response = new()
                {
                    Outcome = outcome,
                    SerializedOutcome = SerializationUtils.SerializeFhir(outcome, ctx.DestinationFormat, ctx.SerializePretty),
                    StatusCode = sc,
                };

                return false;
            }
        }

        bool success = DoInstanceCreate(
            ctx,
            r!,
            out response,
            forceAllowExistingId);

        string sr = response.Resource is null
            ? string.Empty
            : SerializationUtils.SerializeFhir((Resource)response.Resource, ctx.DestinationFormat, ctx.SerializePretty);

        string so = response.Outcome is null
            ? string.Empty
            : SerializationUtils.SerializeFhir((Resource)response.Outcome, ctx.DestinationFormat, ctx.SerializePretty);

        response = response with
        {
            MimeType = ctx.DestinationFormat,
            SerializedResource = sr,
            SerializedOutcome = so,
        };

        return success;
    }

    /// <summary>Executes the instance create operation.</summary>
    /// <param name="ctx">     The request context.</param>
    /// <param name="content"> The content.</param>
    /// <param name="response">[out] The response data.</param>
    /// <param name="forceExistingId">(Optional) True to override configuration and force allowance of existing IDs, useful in transaction processing.</param>
    /// <returns>True if it succeeds, false if it fails.</returns>
    internal bool DoInstanceCreate(
        FhirRequestContext ctx,
        Resource content,
        out FhirResponseContext response,
        bool forceExistingId = false)
    {
        string resourceType = string.IsNullOrEmpty(ctx.ResourceType) ? content.TypeName : ctx.ResourceType;

        if (content.TypeName != resourceType)
        {
            response = new()
            {
                Outcome = SerializationUtils.BuildOutcomeForRequest(
                    HttpStatusCode.UnprocessableEntity,
                    $"Resource type: {content.TypeName} does not match request: {resourceType}",
                    OperationOutcome.IssueType.Invalid),
                StatusCode = HttpStatusCode.UnprocessableEntity,
            };
            return false;
        }

        if (!_store.TryGetValue(resourceType, out IVersionedResourceStore? rs))
        {
            response = new()
            {
                Outcome = SerializationUtils.BuildOutcomeForRequest(
                    HttpStatusCode.NotFound,
                    $"Resource type: {resourceType} is not supported",
                    OperationOutcome.IssueType.NotSupported),
                StatusCode = HttpStatusCode.NotFound,
            };
            return false;
        }

        // A conditional create is triggered only by a resolved TypeCreateConditional interaction
        // or a non-empty If-None-Exist header (a REST create signals "conditional" via
        // If-None-Exist only) AND an effective conditional query that carries at least one real
        // search parameter. Control/result parameters (_format, _pretty, ...) are not search
        // criteria, so a control-param-only query is a normal create — not a conditional one.
        string conditionalQuery = !string.IsNullOrEmpty(ctx.IfNoneExist)
            ? ctx.IfNoneExist
            : ctx.UrlQuery;

        bool isConditionalCreate =
            ((ctx.Interaction == Common.StoreInteractionCodes.TypeCreateConditional) ||
             !string.IsNullOrEmpty(ctx.IfNoneExist)) &&
            FhirCandle.Search.Common.QueryContainsSearchParameters(conditionalQuery);

        IFhirInteractionHook[] hooks = GetHooks(
            resourceType,
            isConditionalCreate ? Common.StoreInteractionCodes.TypeCreateConditional : Common.StoreInteractionCodes.TypeCreate);
        foreach (IFhirInteractionHook hook in hooks)
        {
            if (!hook.HookRequestStates.Contains(Common.HookRequestStateCodes.Pre))
            {
                continue;
            }

            _ = hook.DoInteractionHook(
                ctx,
                this,
                rs,
                content,
                out FhirResponseContext hr);

            // check for the hook indicating processing is complete
            if (hr.StatusCode is not null)
            {
                response = hr;
                return true;
            }

            // if the hook modified the resource, use that moving forward
            if (hr.Resource is not null)
            {
                content = (Resource)hr.Resource;
            }
        }

        // check for conditional create (isConditionalCreate/conditionalQuery computed above)
        if (isConditionalCreate)
        {
            if (ResolveConditionalMatches(ctx, conditionalQuery, [resourceType],
                    out int count, out string matchedKey, out Resource? match, out FhirResponseContext searchResp))
            {
                switch (count)
                {
                    // no matches - continue with store as normal
                    case 0:
                        break;

                    // one match - return the match as if just stored except with OK instead of Created
                    case 1:
                        {
                            Resource r = match!;

                            response = new()
                            {
                                Resource = r,
                                ResourceType = r.TypeName,
                                Id = matchedKey,
                                ETag = string.IsNullOrEmpty(r.Meta?.VersionId) ? string.Empty : $"W/\"{r.Meta.VersionId}\"",
                                LastModified = r.Meta?.LastUpdated is null ? string.Empty : r.Meta.LastUpdated.Value.UtcDateTime.ToString("r"),
                                Location = $"{getBaseUrl(ctx)}/{resourceType}/{matchedKey}",
                                Outcome = SerializationUtils.BuildOutcomeForRequest(
                                    HttpStatusCode.OK,
                                    $"Created {resourceType}/{matchedKey}"),
                                StatusCode = HttpStatusCode.OK,
                            };
                            return true;
                        }

                    // multiple matches - fail the request
                    default:
                        {
                            response = new()
                            {
                                Outcome = SerializationUtils.BuildOutcomeForRequest(
                                    HttpStatusCode.PreconditionFailed,
                                    $"If-None-Exist query returned too many matches: {count}"),
                                StatusCode = HttpStatusCode.PreconditionFailed,
                            };
                            return false;
                        }
                }
            }
            else
            {
                response = new()
                {
                    Outcome = searchResp.Outcome ?? SerializationUtils.BuildOutcomeForRequest(
                        HttpStatusCode.PreconditionFailed,
                        $"If-None-Exist search failed: {ctx.IfNoneExist}"),
                    StatusCode = HttpStatusCode.PreconditionFailed,
                };
                return false;
            }
        }

        // FHIR REST §2.42: on POST (create), the server SHALL ignore the client-supplied
        // Resource.id and assign a server-side id. The gate is the HTTP method, NOT the
        // dispatcher interaction enum — callers may set Interaction = TypeCreate for a
        // non-POST path (e.g., load-from-disk update-as-create, OperationDefinition
        // self-registration) and need the legacy AllowExistingId behavior preserved.
        // Bundle-ingest callers and internal load callers that explicitly want to keep
        // a client-supplied id still pass forceExistingId: true.
        bool isPostCreate = string.Equals(ctx.HttpMethod, "POST", StringComparison.OrdinalIgnoreCase);

        // Strict POST pre-check: client-supplied Resource.id is rejected with 400 per
        // FHIR REST §3.1.0.6 ("the server SHALL assign the id"). Internal load callers
        // (transaction processing, package self-registration) bypass via forceExistingId.
        // Composing solely via AllowExistingId=false would silently re-ID instead of
        // returning the spec-correct status code.
        if (_config.Strict &&
            isPostCreate &&
            !forceExistingId &&
            !string.IsNullOrEmpty(content.Id))
        {
            response = new()
            {
                Outcome = SerializationUtils.BuildOutcomeForStrictRule(
                    HttpStatusCode.BadRequest,
                    "POST/create must not include Resource.id; the server assigns ids on create.",
                    StrictRuleCode.PostClientSuppliedId,
                    _config.FhirVersion,
                    OperationOutcome.IssueType.Invalid),
                StatusCode = HttpStatusCode.BadRequest,
            };
            return false;
        }

        bool allowExistingIdForThisCall = forceExistingId ||
            (!isPostCreate && _config.AllowExistingId);

        // create the resource
        Resource? stored = rs.InstanceCreate(
            ctx,
            content,
            allowExistingIdForThisCall,
            out HttpStatusCode createStatusCode,
            out OperationOutcome createOutcome);
        Resource? sForHook = null;

        foreach (IFhirInteractionHook hook in hooks)
        {
            sForHook ??= (Resource?)stored?.DeepCopy();

            if (hook.HookRequestStates.Contains(Common.HookRequestStateCodes.Post))
            {
                _ = hook.DoInteractionHook(
                        ctx,
                        this,
                        rs,
                        sForHook,
                        out FhirResponseContext hr);

                // check for the hook indicating processing is complete
                if (hr.StatusCode is not null)
                {
                    response = hr;
                    return true;
                }

                // if the hook modified the resource, use that moving forward
                if (hr.Resource is not null)
                {
                    sForHook = (Resource)hr.Resource;
                    stored = sForHook;
                }
            }
        }

        if (stored is null)
        {
            response = new()
            {
                Outcome = createOutcome,
                StatusCode = createStatusCode,
            };
            return false;
        }

        response = new()
        {
            Resource = stored,
            ResourceType = stored.TypeName,
            Id = stored.Id!,
            ETag = string.IsNullOrEmpty(stored.Meta?.VersionId) ? string.Empty : $"W/\"{stored.Meta.VersionId}\"",
            LastModified = stored.Meta?.LastUpdated is null ? string.Empty : stored.Meta.LastUpdated.Value.UtcDateTime.ToString("r"),
            Location = $"{getBaseUrl(ctx)}/{resourceType}/{stored.Id}",
            Outcome = SerializationUtils.BuildOutcomeForRequest(
                HttpStatusCode.Created,
                $"Created {resourceType}/{stored.Id}"),
            StatusCode = HttpStatusCode.Created,
        };
        return true;
    }

    /// <summary>Process a Batch or Transaction bundle.</summary>
    /// <param name="ctx">     The request context.</param>
    /// <param name="response">[out] The response data.</param>
    /// <returns>True if it succeeds, false if it fails.</returns>
    public bool ProcessBundle(
        FhirRequestContext ctx,
        out FhirResponseContext response)
    {
        const string resourceType = "Bundle";

        Resource? r;

        if (ctx.SourceObject is Resource resource)
        {
            r = resource;
        }
        else
        {
            HttpStatusCode sc = SerializationUtils.TryDeserializeFhir(
                ctx.SourceContent,
                ctx.SourceFormat,
                out r,
                out string exMessage);

            if ((!sc.IsSuccessful()) || (r is null))
            {
                OperationOutcome outcome = SerializationUtils.BuildOutcomeForRequest(
                    sc,
                    $"Failed to deserialize resource, format: {ctx.SourceFormat}, error: {exMessage}",
                    OperationOutcome.IssueType.Structure);

                response = new()
                {
                    Outcome = outcome,
                    SerializedOutcome = SerializationUtils.SerializeFhir(outcome, ctx.DestinationFormat, ctx.SerializePretty),
                    StatusCode = sc,
                };

                return false;
            }
        }

        if ((r!.TypeName != resourceType) ||
            (r is not Bundle requestBundle))
        {
            OperationOutcome outcome = SerializationUtils.BuildOutcomeForRequest(
                HttpStatusCode.UnprocessableEntity,
                $"Cannot process non-Bundle resource type ({r.TypeName}) as a Bundle",
                OperationOutcome.IssueType.Invalid);

            response = new()
            {
                Outcome = outcome,
                SerializedOutcome = SerializationUtils.SerializeFhir(outcome, ctx.DestinationFormat, ctx.SerializePretty),
                StatusCode = HttpStatusCode.UnprocessableEntity,
            };

            return false;
        }

        bool success = DoProcessBundle(
            ctx,
            requestBundle,
            out response);

        string sr = response.Resource is null
            ? string.Empty
            : SerializationUtils.SerializeFhir((Resource)response.Resource, ctx.DestinationFormat, ctx.SerializePretty);

        string so = response.Outcome is null
            ? string.Empty
            : SerializationUtils.SerializeFhir((Resource)response.Outcome, ctx.DestinationFormat, ctx.SerializePretty);

        response = response with
        {
            MimeType = ctx.DestinationFormat,
            SerializedResource = sr,
            SerializedOutcome = so,
        };

        return success;
    }

    /// <summary>Executes the process bundle operation.</summary>
    /// <param name="ctx">          The request context.</param>
    /// <param name="requestBundle">The request bundle.</param>
    /// <param name="response">     [out] The response data.</param>
    /// <returns>True if it succeeds, false if it fails.</returns>
    internal bool DoProcessBundle(
        FhirRequestContext ctx,
        Bundle requestBundle,
        out FhirResponseContext response)
    {
        return DoProcessBundle(ctx, requestBundle, out response, null);
    }

    /// <summary>Processes a fresh bundle unit or an explicitly approved nested continuation.</summary>
    private bool DoProcessBundle(
        FhirRequestContext ctx,
        Bundle requestBundle,
        out FhirResponseContext response,
        BundleAdmissionScope? approvedScope)
    {
        // Loading is an exact-state exemption, including recursive bundle dispatch.
        bool loading = _loadState != LoadStateCodes.None;
        if (loading)
        {
            approvedScope = null;
        }

        Bundle responseBundle = new Bundle()
        {
            Id = Guid.NewGuid().ToString(),
        };

        switch (requestBundle.Type)
        {
            case Bundle.BundleType.Transaction:
                responseBundle.Type = Bundle.BundleType.TransactionResponse;
                if (!loading)
                {
                    approvedScope ??= AdmitBundle(ctx, requestBundle, new("Bundle"));
                }

                if (approvedScope?.Denials.Any() == true)
                {
                    RefuseTransaction(requestBundle, responseBundle, approvedScope, TransactionRefusal.Authorization);
                }
                else if (approvedScope?.HasMissingRequiredResource == true)
                {
                    RefuseTransaction(requestBundle, responseBundle, approvedScope, TransactionRefusal.Structure);
                }
                else
                {
                    ProcessTransaction(ctx, requestBundle, responseBundle, approvedScope);
                }
                break;

            case Bundle.BundleType.Batch:
                responseBundle.Type = Bundle.BundleType.BatchResponse;
                if (loading || (approvedScope is not null))
                {
                    ProcessBatch(ctx, requestBundle, responseBundle, approvedScope);
                }
                else
                {
                    ProcessAdmittedBatch(ctx, requestBundle, responseBundle);
                }
                break;

            default:
                {
                    OperationOutcome outcome = SerializationUtils.BuildOutcomeForRequest(
                        HttpStatusCode.UnprocessableEntity,
                        $"Unsupported Bundle process request! Type: {requestBundle.Type}",
                        OperationOutcome.IssueType.NotSupported);

                    response = new()
                    {
                        Outcome = outcome,
                        SerializedOutcome = SerializationUtils.SerializeFhir(outcome, ctx.DestinationFormat, ctx.SerializePretty),
                        StatusCode = HttpStatusCode.UnprocessableEntity,
                    };

                    return false;
                }
        }

        response = new()
        {
            Resource = responseBundle,
            Outcome = SerializationUtils.BuildOutcomeForRequest(HttpStatusCode.OK, $"Processed {requestBundle.Type} bundle"),
            StatusCode = HttpStatusCode.OK,
        };

        return true;
    }

    /// <summary>Instance delete.</summary>
    /// <param name="ctx">     The request context.</param>
    /// <param name="response">[out] The response data.</param>
    /// <returns>True if it succeeds, false if it fails.</returns>
    public bool InstanceDelete(
        FhirRequestContext ctx,
        out FhirResponseContext response)
    {
        bool success = DoInstanceDelete(
            ctx,
            out response);

        string sr = response.Resource is null
            ? string.Empty
            : SerializationUtils.SerializeFhir((Resource)response.Resource, ctx.DestinationFormat, ctx.SerializePretty);

        string so = response.Outcome is null
            ? string.Empty
            : SerializationUtils.SerializeFhir((Resource)response.Outcome, ctx.DestinationFormat, ctx.SerializePretty);

        response = response with
        {
            MimeType = ctx.DestinationFormat,
            SerializedResource = sr,
            SerializedOutcome = so,
        };

        return success;
    }

    /// <summary>Executes the instance delete operation.</summary>
    /// <param name="ctx">     The request context.</param>
    /// <param name="response">[out] The response data.</param>
    /// <returns>True if it succeeds, false if it fails.</returns>
    internal bool DoInstanceDelete(
        FhirRequestContext ctx,
        out FhirResponseContext response)
    {
        if (!_store.TryGetValue(ctx.ResourceType, out IVersionedResourceStore? rs))
        {
            response = new()
            {
                Outcome = SerializationUtils.BuildOutcomeForRequest(
                    HttpStatusCode.NotFound,
                    $"Resource type: {ctx.ResourceType} is not supported",
                    OperationOutcome.IssueType.NotSupported),
                StatusCode = HttpStatusCode.NotFound,
            };
            return false;
        }

        IFhirInteractionHook[] hooks = GetHooks(ctx.ResourceType, Common.StoreInteractionCodes.InstanceDelete);
        foreach (IFhirInteractionHook hook in hooks)
        {
            if (!hook.HookRequestStates.Contains(Common.HookRequestStateCodes.Pre))
            {
                continue;
            }

            _ = hook.DoInteractionHook(
                ctx,
                this,
                rs,
                null,
                out FhirResponseContext hr);

            // check for the hook indicating processing is complete
            if (hr.StatusCode is not null)
            {
                response = hr;
                return true;
            }
        }

        // attempt delete
        Resource? resource = rs.InstanceDelete(ctx.Id, _protectedResources);

        Resource? sForHook = null;

        foreach (IFhirInteractionHook hook in hooks)
        {
            sForHook ??= (Resource?)resource?.DeepCopy();
            if (hook.HookRequestStates.Contains(Common.HookRequestStateCodes.Post))
            {
                _ = hook.DoInteractionHook(
                        ctx,
                        this,
                        rs,
                        sForHook,
                        out FhirResponseContext hr);

                // check for the hook indicating processing is complete
                if (hr.StatusCode is not null)
                {
                    response = hr;
                    return true;
                }

                // if the hook modified the resource, use that moving forward
                if (hr.Resource is not null)
                {
                    sForHook = (Resource)hr.Resource;
                    resource = sForHook;
                }
            }
        }

        if (resource is null)
        {
            response = new()
            {
                Outcome = SerializationUtils.BuildOutcomeForRequest(
                    HttpStatusCode.NotFound,
                    $"Resource {ctx.ResourceType}/{ctx.Id} not found"),
                StatusCode = HttpStatusCode.NotFound,
            };
            return false;
        }

        response = new()
        {
            Resource = resource,
            ResourceType = resource.TypeName,
            Id = resource.Id!,
            Outcome = SerializationUtils.BuildOutcomeForRequest(HttpStatusCode.OK, $"Deleted {ctx.ResourceType}/{ctx.Id}"),
            StatusCode = HttpStatusCode.OK,
        };
        return true;
    }

    /// <summary>Attempts to read with minimal processing (e.g., no Hooks are called).</summary>
    /// <param name="resourceType">Type of the resource.</param>
    /// <param name="id">          [out] The identifier.</param>
    /// <param name="resource">    [out] The resource.</param>
    /// <returns>True if it succeeds, false if it fails.</returns>
    public bool TryInstanceRead(string resourceType, string id, out object? resource)
    {
        if ((!_store.TryGetValue(resourceType, out IVersionedResourceStore? rs)) ||
            (!rs.TryGetValue(id, out Hl7.Fhir.Model.Resource? r)))
        {
            resource = null;
            return false;
        }

        resource = r.DeepCopy();
        return true;
    }

    /// <summary>Instance read.</summary>
    /// <param name="ctx">     The request context.</param>
    /// <param name="response">[out] The response and related information</param>
    /// <returns>A HttpStatusCode.</returns>
    public bool InstanceRead(
        FhirRequestContext ctx,
        out FhirResponseContext response)
    {
        bool success = DoInstanceRead(ctx, out response);

        string summaryFlag = string.IsNullOrEmpty(ctx.SerializeSummaryFlag)
            ? System.Web.HttpUtility.ParseQueryString(ctx.UrlQuery)["_summary"] ?? string.Empty
            : ctx.SerializeSummaryFlag;

        string sr = response.Resource is null
            ? string.Empty
            : SerializationUtils.SerializeFhir((Resource)response.Resource, ctx.DestinationFormat, ctx.SerializePretty, summaryFlag);

        string so = response.Outcome is null
            ? string.Empty
            : SerializationUtils.SerializeFhir((Resource)response.Outcome, ctx.DestinationFormat, ctx.SerializePretty);

        response = response with
        {
            MimeType = ctx.DestinationFormat,
            SerializedResource = sr,
            SerializedOutcome = so,
        };

        return success;
    }

    /// <summary>Executes the instance read operation.</summary>
    /// <param name="ctx">     The request context.</param>
    /// <param name="response">[out] The response data.</param>
    /// <returns>True if it succeeds, false if it fails.</returns>
    internal bool DoInstanceRead(
        FhirRequestContext ctx,
        out FhirResponseContext response)
    {
        if (string.IsNullOrEmpty(ctx.ResourceType))
        {
            response = new()
            {
                Outcome = SerializationUtils.BuildOutcomeForRequest(
                    HttpStatusCode.BadRequest,
                    "Resource type is required",
                    OperationOutcome.IssueType.Structure),
                StatusCode = HttpStatusCode.BadRequest,
            };
            return false;
        }

        if (!_store.TryGetValue(ctx.ResourceType, out IVersionedResourceStore? rs))
        {
            response = new()
            {
                Outcome = SerializationUtils.BuildOutcomeForRequest(
                    HttpStatusCode.NotFound,
                    $"Resource type: {ctx.ResourceType} is not supported",
                    OperationOutcome.IssueType.NotSupported),
                StatusCode = HttpStatusCode.NotFound,
            };
            return false;
        }

        if (string.IsNullOrEmpty(ctx.Id))
        {
            response = new()
            {
                Outcome = SerializationUtils.BuildOutcomeForRequest(
                    HttpStatusCode.BadRequest,
                    "ID required for instance level read.",
                    OperationOutcome.IssueType.Structure),
                StatusCode = HttpStatusCode.BadRequest,
            };
            return false;
        }

        IFhirInteractionHook[] hooks = GetHooks(ctx.ResourceType, Common.StoreInteractionCodes.InstanceRead);
        foreach (IFhirInteractionHook hook in hooks)
        {
            if (!hook.HookRequestStates.Contains(Common.HookRequestStateCodes.Pre))
            {
                continue;
            }

            _ = hook.DoInteractionHook(
                ctx,
                this,
                rs,
                null,
                out FhirResponseContext hr);

            // check for the hook indicating processing is complete
            if (hr.StatusCode is not null)
            {
                return FinishVisibilityHook(ctx, hr, 'r', out response);
            }
        }

        Resource? r = rs.InstanceRead(ctx.Id);
        if (hooks.Length != 0 && r is not null && !CanReturn(ctx, r, 'r'))
        {
            return DenyVisibility(out response);
        }

        Resource? sForHook = null;

        foreach (IFhirInteractionHook hook in hooks)
        {
            sForHook ??= (Resource?)r?.DeepCopy();

            if (hook.HookRequestStates.Contains(Common.HookRequestStateCodes.Post))
            {
                _ = hook.DoInteractionHook(
                        ctx,
                        this,
                        rs,
                        sForHook,
                        out FhirResponseContext hr);

                if (hr.StatusCode is not null)
                {
                    return FinishVisibilityHook(ctx, hr, 'r', out response);
                }

                if (hr.Resource is not null)
                {
                    if (RequiresHookCheck(ctx) && hr.Resource is not Resource)
                    {
                        return DenyVisibility(out response);
                    }
                    sForHook = (Resource?)hr.Resource;
                    r = sForHook;
                }
            }
        }

        if (r is null)
        {
            response = new()
            {
                Outcome = SerializationUtils.BuildOutcomeForRequest(
                    HttpStatusCode.NotFound,
                    $"Resource: {ctx.ResourceType}/{ctx.Id} not found",
                    OperationOutcome.IssueType.Exception),
                StatusCode = HttpStatusCode.NotFound,
            };

            return false;
        }

        if (!CanReturn(ctx, r, 'r'))
        {
            return DenyVisibility(out response);
        }

        string eTag = string.IsNullOrEmpty(r.Meta?.VersionId) ? string.Empty : $"W/\"{r.Meta.VersionId}\"";

        if ((!string.IsNullOrEmpty(ctx.IfMatch)) &&
            (!eTag.Equals(ctx.IfMatch, StringComparison.Ordinal)))
        {
            response = new()
            {
                Outcome = SerializationUtils.BuildOutcomeForRequest(
                    HttpStatusCode.PreconditionFailed,
                    $"If-Match: {ctx.IfMatch} does not equal found eTag: {eTag}",
                    OperationOutcome.IssueType.BusinessRule),
                StatusCode = HttpStatusCode.PreconditionFailed,
            };

            return false;
        }

        string lastModified = r.Meta?.LastUpdated is null ? string.Empty : r.Meta.LastUpdated.Value.UtcDateTime.ToString("r");

        if ((!string.IsNullOrEmpty(ctx.IfModifiedSince)) &&
            (string.Compare(lastModified, ctx.IfModifiedSince, StringComparison.Ordinal) < 0))
        {
            response = new()
            {
                Outcome = SerializationUtils.BuildOutcomeForRequest(
                    HttpStatusCode.NotModified,
                    $"Last modified: {lastModified} is prior to If-Modified-Since: {ctx.IfModifiedSince}",
                    OperationOutcome.IssueType.Informational),
                ETag = eTag,
                LastModified = lastModified,
                StatusCode = HttpStatusCode.NotModified,
            };

            return true;
        }

        if (ctx.IfNoneMatch.Equals("*", StringComparison.Ordinal))
        {
            response = new()
            {
                Outcome = SerializationUtils.BuildOutcomeForRequest(
                    HttpStatusCode.PreconditionFailed,
                    "Prior version exists, but If-None-Match is *"),
                StatusCode = HttpStatusCode.PreconditionFailed,
            };

            return false;
        }

        if (!string.IsNullOrEmpty(ctx.IfNoneMatch))
        {
            if ( _config.SupportNotChanged && ctx.IfNoneMatch.Equals(eTag, StringComparison.Ordinal) )
            {
                response = new()
                {
                    Outcome = SerializationUtils.BuildOutcomeForRequest(
                        HttpStatusCode.NotModified,
                        $"Read {ctx.ResourceType}/{ctx.Id} found version: {eTag}, equals If-None-Match: {ctx.IfNoneMatch}"),
                    StatusCode = HttpStatusCode.NotModified,
                };

                return false;
            }
        }

        response = new()
        {
            Resource = r,
            ResourceType = r.TypeName,
            Id = r.Id!,
            ETag = eTag,
            LastModified = lastModified,
            Location = string.IsNullOrEmpty(r.Id) ? string.Empty : $"{getBaseUrl(ctx)}/{r.TypeName}/{r.Id}",
            Outcome = SerializationUtils.BuildOutcomeForRequest(HttpStatusCode.OK, $"Read {r.TypeName}/{r.Id}"),
            StatusCode = HttpStatusCode.OK,
        };

        return true;
    }

    /// <summary>Attempts to update.</summary>
    /// <param name="content">     The content.</param>
    /// <param name="mimeType">    Type of the mime.</param>
    /// <param name="resourceType">[out] Type of the resource.</param>
    /// <param name="id">          [out] The identifier.</param>
    /// <returns>True if it succeeds, false if it fails.</returns>
    public bool TryInstanceUpdate(
        string content,
        string mimeType,
        out string resourceType,
        out string id)
    {
        HttpStatusCode sc = SerializationUtils.TryDeserializeFhir(
            content,
            mimeType,
            out Resource? r,
            out _,
            _loadState == LoadStateCodes.Read);

        if ((!sc.IsSuccessful()) || (r is null))
        {
            resourceType = string.Empty;
            id = string.Empty;
            return false;
        }

        return TryInstanceUpdate(r, out resourceType, out id);
    }


    /// <summary>Attempts to update.</summary>
    /// <param name="resource">    The resource.</param>
    /// <param name="resourceType">[out] Type of the resource.</param>
    /// <param name="id">          [out] The identifier.</param>
    /// <returns>True if it succeeds, false if it fails.</returns>
    public bool TryInstanceUpdate(
        object? resource,
        out string resourceType,
        out string id)
    {
        if (resource is not Hl7.Fhir.Model.Resource r)
        {
            resourceType = string.Empty;
            id = string.Empty;
            return false;
        }

        resourceType = r.TypeName;

        if (string.IsNullOrEmpty(r.Id))
        {
            r.Id = Guid.NewGuid().ToString();
        }

        id = r.Id;

        if (!_store.TryGetValue(resourceType, out IVersionedResourceStore? rs))
        {
            return false;
        }

        if ((!_config.AllowCreateAsUpdate) &&
            (!((IReadOnlyDictionary<string, Hl7.Fhir.Model.Resource>)rs).ContainsKey(id)))
        {
            return false;
        }

        FhirRequestContext ctx = new()
        {
            TenantName = _config.ControllerName,
            Store = this,
            HttpMethod = "PUT",
            Url = _config.BaseUrl + "/" + resourceType + "/" + id,
            UrlPath = resourceType + "/" + id,
            Authorization = null,
            Interaction = Common.StoreInteractionCodes.InstanceUpdate,
            ResourceType = resourceType,
            Id = id,
        };

        bool success = DoInstanceUpdate(
            ctx,
            r,
            out _);

        return success;
    }

    /// <summary>Instance update.</summary>
    /// <param name="ctx">     The request context.</param>
    /// <param name="response">[out] The response data.</param>
    /// <returns>True if it succeeds, false if it fails.</returns>
    public bool InstanceUpdate(
        FhirRequestContext ctx,
        out FhirResponseContext response)
    {
        if (ctx.SourceObject is not Resource r)
        {
            // if we do not have a resource already, check for content we can deserialize
            if (string.IsNullOrEmpty(ctx.SourceContent) ||
                string.IsNullOrEmpty(ctx.SourceFormat))
            {
                response = new()
                {
                    Outcome = SerializationUtils.BuildOutcomeForRequest(
                        HttpStatusCode.BadRequest,
                        "Resource is required",
                        OperationOutcome.IssueType.Structure),
                    StatusCode = HttpStatusCode.BadRequest,
                };
                return false;
            }

            HttpStatusCode sc = SerializationUtils.TryDeserializeFhir(
                ctx.SourceContent,
                ctx.SourceFormat,
                out Resource? deserializeResource,
                out string exMessage);

            if ((!sc.IsSuccessful()) || (deserializeResource is null))
            {
                OperationOutcome outcome = SerializationUtils.BuildOutcomeForRequest(
                    sc,
                    $"Failed to deserialize resource, format: {ctx.SourceFormat}, error: {exMessage}",
                    OperationOutcome.IssueType.Structure);

                response = new()
                {
                    Outcome = outcome,
                    SerializedOutcome = SerializationUtils.SerializeFhir(outcome, ctx.DestinationFormat, ctx.SerializePretty),
                    StatusCode = sc,
                };

                return false;
            }

            r = deserializeResource;
        }

        bool success = DoInstanceUpdate(
            ctx,
            r,
            out response);

        string sr = response.Resource is null
            ? string.Empty
            : SerializationUtils.SerializeFhir((Resource)response.Resource, ctx.DestinationFormat, ctx.SerializePretty);

        string so = response.Outcome is null
            ? string.Empty
            : SerializationUtils.SerializeFhir((Resource)response.Outcome, ctx.DestinationFormat, ctx.SerializePretty);

        response = response with
        {
            MimeType = ctx.DestinationFormat,
            SerializedResource = sr,
            SerializedOutcome = so,
        };

        return success;
    }

    /// <summary>Executes the instance update operation.</summary>
    /// <param name="ctx">     The request context.</param>
    /// <param name="content"> The content.</param>
    /// <param name="response">[out] The response data.</param>
    /// <returns>True if it succeeds, false if it fails.</returns>
    internal bool DoInstanceUpdate(
        FhirRequestContext ctx,
        Resource content,
        out FhirResponseContext response)
    {
        string resourceType = string.IsNullOrEmpty(ctx.ResourceType) ? content.TypeName : ctx.ResourceType;
        string id = ctx.Id;

        if (_loadState == LoadStateCodes.Read)
        {
            // allow empty ids during load
            if (string.IsNullOrEmpty(id))
            {
                id = content.Id!;
            }
        }

        if (content.TypeName != resourceType)
        {
            response = new()
            {
                Outcome = SerializationUtils.BuildOutcomeForRequest(
                    HttpStatusCode.UnprocessableEntity,
                    $"Resource type: {content.TypeName} does not match request: {resourceType}",
                    OperationOutcome.IssueType.Invalid),
                StatusCode = HttpStatusCode.UnprocessableEntity,
            };
            return false;
        }

        if (!_store.TryGetValue(resourceType, out IVersionedResourceStore? rs))
        {
            response = new()
            {
                Outcome = SerializationUtils.BuildOutcomeForRequest(
                    HttpStatusCode.NotFound,
                    $"Resource type: {resourceType} is not supported",
                    OperationOutcome.IssueType.NotSupported),
                StatusCode = HttpStatusCode.NotFound,
            };
            return false;
        }

        // FHIR REST update: "If no id element is provided, or the id disagrees with
        // the id in the URL, the server SHALL respond with an HTTP 400 error code".
        // A URL/body id disagreement is always rejected. Under --strict we return the
        // spec-mandated 400; the default returns 422, because the request is
        // well-formed FHIR that is semantically inconsistent, and that distinction is
        // more useful to clients.
        if (!string.IsNullOrEmpty(id) &&
            !string.IsNullOrEmpty(content.Id) &&
            !id.Equals(content.Id, StringComparison.Ordinal))
        {
            HttpStatusCode mismatchSc = _config.Strict
                ? HttpStatusCode.BadRequest
                : HttpStatusCode.UnprocessableEntity;
            response = new()
            {
                Outcome = SerializationUtils.BuildOutcomeForStrictRule(
                    mismatchSc,
                    $"URL id '{id}' does not match resource id '{content.Id}'",
                    StrictRuleCode.PutBodyIdMismatch,
                    _config.FhirVersion,
                    OperationOutcome.IssueType.Invalid),
                StatusCode = mismatchSc,
            };
            return false;
        }

        // FHIR REST update: Resource.id SHALL be present in the body on PUT (same
        // spec sentence as above). Under --strict we reject with the spec-mandated
        // 400; the lenient default (preserving historical behavior) stamps the URL id
        // onto an empty body id and falls through.
        if (!string.IsNullOrEmpty(id) && string.IsNullOrEmpty(content.Id))
        {
            if (_config.Strict)
            {
                response = new()
                {
                    Outcome = SerializationUtils.BuildOutcomeForStrictRule(
                        HttpStatusCode.BadRequest,
                        $"Resource.id is required on PUT and must equal the URL id '{id}'.",
                        StrictRuleCode.PutEmptyBodyId,
                        _config.FhirVersion,
                        OperationOutcome.IssueType.Required),
                    StatusCode = HttpStatusCode.BadRequest,
                };
                return false;
            }

            content.Id = id;
        }

        // Strict-only id semantics. Skipped during load (load callers may have
        // pre-existing non-conforming ids that we don't want to re-validate) and
        // during conditional updates (no URL id segment is present; the conditional
        // path manufactures a guid when no match is found).
        if (_config.Strict && _loadState == LoadStateCodes.None)
        {
            // Reject ill-formed URL id under strict (only meaningful for instance
            // PUT — conditional PUT has no URL id segment).
            if ((ctx.Interaction != Common.StoreInteractionCodes.InstanceUpdateConditional) &&
                !string.IsNullOrEmpty(id) &&
                !_fhirIdRegex.IsMatch(id))
            {
                response = new()
                {
                    Outcome = SerializationUtils.BuildOutcomeForStrictRule(
                        HttpStatusCode.BadRequest,
                        $"URL id '{id}' does not match the FHIR id datatype regex [A-Za-z0-9\\-\\.]{{1,64}}.",
                        StrictRuleCode.ResourceIdRegex,
                        _config.FhirVersion,
                        OperationOutcome.IssueType.Invalid),
                    StatusCode = HttpStatusCode.BadRequest,
                };
                return false;
            }

            // Defensive: body id must also conform. Reachable when URL id is empty
            // (which would already be caught above for non-conditional PUTs) or
            // when the body id passes the URL/body mismatch check (i.e., they
            // agree but both are non-conforming).
            if (!string.IsNullOrEmpty(content.Id) &&
                !_fhirIdRegex.IsMatch(content.Id))
            {
                response = new()
                {
                    Outcome = SerializationUtils.BuildOutcomeForStrictRule(
                        HttpStatusCode.BadRequest,
                        $"Resource.id '{content.Id}' does not match the FHIR id datatype regex [A-Za-z0-9\\-\\.]{{1,64}}.",
                        StrictRuleCode.ResourceIdRegex,
                        _config.FhirVersion,
                        OperationOutcome.IssueType.Invalid),
                    StatusCode = HttpStatusCode.BadRequest,
                };
                return false;
            }

            // PUT-on-missing under strict returns 404 (not the lenient 400 the
            // underlying AllowCreateAsUpdate=false path would produce). Only
            // applied to instance PUT — the conditional-update path resolves the
            // id from search results below and handles its own no-match case via
            // 412.
            if ((ctx.Interaction != Common.StoreInteractionCodes.InstanceUpdateConditional) &&
                !string.IsNullOrEmpty(id) &&
                !((IReadOnlyDictionary<string, Hl7.Fhir.Model.Resource>)rs).ContainsKey(id))
            {
                response = new()
                {
                    Outcome = SerializationUtils.BuildOutcomeForStrictRule(
                        HttpStatusCode.NotFound,
                        $"Resource {resourceType}/{id} does not exist; PUT cannot create resources under strict mode.",
                        StrictRuleCode.PutCreateAsUpdateDisallowed,
                        _config.FhirVersion,
                        OperationOutcome.IssueType.NotFound),
                    StatusCode = HttpStatusCode.NotFound,
                };
                return false;
            }
        }

        HttpStatusCode sc;

        IFhirInteractionHook[] hooks = GetHooks(
            ctx.ResourceType,
            ctx.Interaction == Common.StoreInteractionCodes.InstanceUpdateConditional ? Common.StoreInteractionCodes.InstanceUpdateConditional : Common.StoreInteractionCodes.InstanceUpdate);
        foreach (IFhirInteractionHook hook in hooks)
        {
            if (!hook.HookRequestStates.Contains(Common.HookRequestStateCodes.Pre))
            {
                continue;
            }

            _ = hook.DoInteractionHook(
                ctx,
                this,
                rs,
                content,
                out FhirResponseContext hr);

            // check for the hook indicating processing is complete
            if (hr.StatusCode is not null)
            {
                response = hr;
                return true;
            }

            // if the hook modified the resource, use that moving forward
            if (hr.Resource is not null)
            {
                content = (Resource)hr.Resource;
            }
        }

        OperationOutcome outcome;

        // check for conditional update
        if (ctx.Interaction == Common.StoreInteractionCodes.InstanceUpdateConditional)
        {
            // A conditional update MUST carry at least one real search parameter. The REST
            // controller hard-sets InstanceUpdateConditional for ANY non-empty query (including a
            // control-only one such as ?_format=json), so a control-only conditional update is
            // rejected here rather than running an unfiltered "match everything" search.
            if (!FhirCandle.Search.Common.QueryContainsSearchParameters(ctx.UrlQuery))
            {
                response = new()
                {
                    Outcome = SerializationUtils.BuildOutcomeForRequest(
                        HttpStatusCode.BadRequest,
                        "Conditional update requires search criteria",
                        OperationOutcome.IssueType.Required),
                    StatusCode = HttpStatusCode.BadRequest,
                };
                return false;
            }

            if (ResolveConditionalMatches(ctx, ctx.UrlQuery, [ctx.ResourceType],
                    out int count, out string matchedId, out _, out FhirResponseContext searchResp))
            {
                switch (count)
                {
                    // no matches - continue with update as create
                    case 0:
                        {
                            // conditional update with 0 matches → create the resource
                            if (string.IsNullOrEmpty(content.Id))
                            {
                                content.Id = Guid.NewGuid().ToString("N");
                            }

                            id = content.Id;
                        }
                        break;

                    // one match - check extra conditions and continue with update if they pass
                    case 1:
                        {
                            if (!string.IsNullOrEmpty(id))
                            {
                                // explicit id was provided — verify it matches
                                if (!matchedId.Equals(id, StringComparison.Ordinal))
                                {
                                    response = new()
                                    {
                                        Outcome = SerializationUtils.BuildOutcomeForRequest(
                                            HttpStatusCode.PreconditionFailed,
                                            $"Conditional update query returned a match with a id: {matchedId}, expected {id}"),
                                        StatusCode = HttpStatusCode.PreconditionFailed,
                                    };
                                    return false;
                                }
                            }
                            else
                            {
                                // no id in URL (conditional update) — adopt the matched resource's id
                                id = matchedId;
                                content.Id = matchedId;
                            }
                        }
                        break;

                    // multiple matches - fail the request
                    default:
                        {
                            response = new()
                            {
                                Outcome = SerializationUtils.BuildOutcomeForRequest(
                                    HttpStatusCode.PreconditionFailed,
                                    $"Conditional update query returned too many matches: {count}"),
                                StatusCode = HttpStatusCode.PreconditionFailed,
                            };
                            return false;
                        }
                }
            }
            else
            {
                response = new()
                {
                    Outcome = searchResp.Outcome ?? SerializationUtils.BuildOutcomeForRequest(
                        HttpStatusCode.PreconditionFailed,
                        $"Conditional update query failed: {ctx.UrlQuery}"),
                    StatusCode = HttpStatusCode.PreconditionFailed,
                };
                return false;
            }
        }

        Resource? resource = rs.InstanceUpdate(
            content,
            _config.AllowCreateAsUpdate,
            ctx.IfMatch,
            ctx.IfNoneMatch,
            _protectedResources,
            out sc,
            out outcome);

        Resource? sForHook = null;

        foreach (IFhirInteractionHook hook in hooks)
        {
            sForHook ??= (Resource?)resource?.DeepCopy();
            if (hook.HookRequestStates.Contains(Common.HookRequestStateCodes.Post))
            {
                _ = hook.DoInteractionHook(
                        ctx,
                        this,
                        rs,
                        sForHook,
                        out FhirResponseContext hr);

                // check for the hook indicating processing is complete
                if (hr.StatusCode is not null)
                {
                    response = hr;
                    return true;
                }

                // if the hook modified the resource, use that moving forward
                if (hr.Resource is not null)
                {
                    sForHook = (Resource)hr.Resource;
                    resource = sForHook;
                }
            }
        }

        if (resource is null)
        {
            response = new()
            {
                Outcome = outcome,
                StatusCode = sc,
            };
            return false;
        }

        response = new()
        {
            Resource = resource,
            ResourceType = resource.TypeName,
            Id = resource.Id!,
            ETag = string.IsNullOrEmpty(resource.Meta?.VersionId) ? string.Empty : $"W/\"{resource.Meta.VersionId}\"",
            LastModified = resource.Meta?.LastUpdated is null ? string.Empty : resource.Meta.LastUpdated.Value.UtcDateTime.ToString("r"),
            Location = $"{getBaseUrl(ctx)}/{resourceType}/{resource.Id}",
            Outcome = outcome,
            StatusCode = sc,
        };
        return true;
    }

    /// <summary>
    /// Registers a new compartment definition in the FHIR store.
    /// </summary>
    /// <param name="compartmentDefinition">The compartment definition to register.</param>
    /// <returns>True if the compartment definition was successfully registered; otherwise, false.</returns>
    /// <remarks>
    /// This method attempts to parse the provided compartment definition and add it to the store.
    /// If the compartment type is not supported or an error occurs during parsing, the method returns false.
    /// </remarks>
    public bool RegisterCompartmentDefinition(object compartmentDefinition)
    {
        try
        {
            if (compartmentDefinition is not CompartmentDefinition cd)
            {
                AfterMutation("CompartmentDiagnostic", () => Console.WriteLine("CompartmentDefinition: resource is not a CompartmentDefinition"), diagnostic: true);
                return false;
            }

            // try to parse the definition
            ParsedCompartment parsed = new(cd);

            if (!_store.ContainsKey(parsed.CompartmentType))
            {
                AfterMutation("CompartmentDiagnostic", () => Console.WriteLine($"CompartmentDefinition: resource type {parsed.CompartmentType} not supported for requested compartment {cd.Url}"), diagnostic: true);
                return false;
            }

            _compartments[parsed.CompartmentType] = parsed;

            return true;
        }
        catch (Exception ex)
        {
            AfterMutation("CompartmentDiagnostic", () => Console.WriteLine($"Error parsing CompartmentDefinition: {ex.Message}"), diagnostic: true);
            return false;
        }
    }

    /// <summary>
    /// Removes a compartment definition from the store.
    /// </summary>
    /// <param name="compartmentType">The type of the compartment to remove.</param>
    public void RemoveCompartmentDefinition(string compartmentType)
    {
        if (!_compartments.ContainsKey(compartmentType))
        {
            return;
        }

        _compartments.Remove(compartmentType);
    }

    /// <summary>
    /// Attempts to add an executable search parameter to a given resource.
    /// </summary>
    /// <param name="resourceType">Type of the resource.</param>
    /// <param name="spDefinition">The sp definition.</param>
    /// <returns>True if it succeeds, false if it fails.</returns>
    public bool TrySetExecutableSearchParameter(string resourceType, SearchParamDefinition spDefinition)
    {
        if (!_store.TryGetValue(resourceType, out IVersionedResourceStore? rs))
        {
            return false;
        }

        string c = resourceType + "." + spDefinition.Name;

        lock (_spLockObject)
        {
            if (_compiledSearchParameters.ContainsKey(c))
            {
                _ = _compiledSearchParameters.TryRemove(c, out _);
            }
        }

        _capabilitiesAreStale = true;
        rs.SetExecutableSearchParameter(spDefinition);
        return true;
    }

    /// <summary>Attempts to remove an executable search parameter to a given resource.</summary>
    /// <param name="resourceType">Type of the resource.</param>
    /// <param name="name">        The sp name/code/id.</param>
    /// <returns>True if it succeeds, false if it fails.</returns>
    public bool TryRemoveExecutableSearchParameter(string resourceType, string name)
    {
        if (!_store.TryGetValue(resourceType, out IVersionedResourceStore? rs))
        {
            return false;
        }

        string c = resourceType + "." + name;

        lock (_spLockObject)
        {
            if (_compiledSearchParameters.ContainsKey(c))
            {
                _ = _compiledSearchParameters.TryRemove(c, out _);
            }
        }

        _capabilitiesAreStale = true;
        rs.RemoveExecutableSearchParameter(name);
        return true;
    }

    /// <summary>
    /// Retrieves a list of search parameters for a specified FHIR resource type.
    /// </summary>
    /// <param name="resourceName">
    /// The name of the FHIR resource type to retrieve search parameters for. If <c>null</c>,
    /// returns parameters for the generic "Resource" type.
    /// </param>
    /// <returns>
    /// A list of tuples containing the resource name, search parameter name, code, description, and search type.
    /// </returns>
    public List<(string ResourceName, string? Name, string? Code, string? Description, string? SearchType)> GetSearchParameters(string? resourceName)
    {
        List<(string ResourceName, string? Name, string? Code, string? Description, string? SearchType)> results = [];

        string rn = resourceName ?? "Resource";

        // iterate over the all resource parameters
        foreach (SearchParamDefinition spd in ParsedSearchParameter._allResourceParameters.Values)
        {
            results.Add((rn, spd.Name, spd.Code, spd.Description, EnumUtility.GetLiteral(spd.Type)));
        }

        // check if we have a resource name and we have a store for it
        if (string.IsNullOrEmpty(resourceName) ||
            !_store.TryGetValue(resourceName, out IVersionedResourceStore? rs))
        {
            return results;
        }

        foreach (SearchParamDefinition spd in rs.GetSearchParamDefinitions())
        {
            results.Add((resourceName, spd.Name, spd.Code, spd.Description, EnumUtility.GetLiteral(spd.Type)));
        }

        return results;
    }

    /// <summary>
    /// Attempts to get search parameter definition a SearchParamDefinition from the given
    /// string.
    /// </summary>
    /// <param name="resourceName">    [out] The resource.</param>
    /// <param name="spName">        The name.</param>
    /// <param name="spDefinition">[out] The sp definition.</param>
    /// <returns>True if it succeeds, false if it fails.</returns>
    public bool TryGetSearchParamDefinition(string resourceName, string spName, out SearchParamDefinition? spDefinition)
    {
        if (!_store.TryGetValue(resourceName, out IVersionedResourceStore? rs))
        {
            spDefinition = null;
            return false;
        }

        if (ParsedSearchParameter._allResourceParameters.TryGetValue(spName, out spDefinition))
        {
            return true;
        }

        return rs.TryGetSearchParamDefinition(spName, out spDefinition);
    }

    /// <summary>Compile FHIR path criteria.</summary>
    /// <param name="fpc">The fpc.</param>
    /// <returns>A CompiledExpression.</returns>
    public static CompiledExpression CompileFhirPathCriteria(string fpc)
    {
        //MatchCollection matches = _fhirpathVarMatcher().Matches(fpc);

        //// replace the variable with a resolve call
        //foreach (string matchValue in matches.Select(m => m.Value).Distinct())
        //{
        //    fpc = fpc.Replace(matchValue, $"'{FhirPathVariableResolver._fhirPathPrefix}{matchValue.Substring(1)}'.resolve()");
        //}

        return _compiler.Compile(fpc);
    }

    /// <summary>Processes a parsed SubscriptionTopic resource.</summary>
    /// <param name="topic"> The topic.</param>
    /// <param name="remove">(Optional) True to remove.</param>
    /// <returns>True if it succeeds, false if it fails.</returns>
    public bool StoreProcessSubscriptionTopic(ParsedSubscriptionTopic topic, bool remove = false)
    {
        using MutationScope mutation = BeginMutation();
        List<SubscriptionChangedEventArgs> changes = [];
        List<string> diagnostics = [];
        bool result;
        lock (SubscriptionLifecycleLock)
        {
            result = ProcessSubscriptionTopicLocked(topic, remove);
            if (!remove)
            {
                foreach (ParsedSubscription subscription in _subscriptions.Values.Where(subscription => subscription.TopicUrl == topic.Url))
                {
                    RemoveSubscriptionBindingsLocked(subscription);
                    InstallSubscriptionBindingsLocked(subscription, diagnostics);
                }
            }
        }
        PublishSubscriptionChanges(changes, diagnostics);
        return result;
    }

    private bool ProcessSubscriptionTopicLocked(ParsedSubscriptionTopic topic, bool remove)
    {
        if (remove)
        {
            if (!_topics.TryRemove(topic.Url, out _))
            {
                return false;
            }

            // remove from all resources
            foreach (IVersionedResourceStore rs in _store.Values)
            {
                rs.RemoveExecutableSubscriptionTopic(topic.Url);
            }

            return true;
        }

        bool priorExisted = _topics.ContainsKey(topic.Url);

        // set our local reference
        if (priorExisted)
        {
            _topics[topic.Url] = topic;
        }
        else
        {
            _ = _topics.TryAdd(topic.Url, topic);
        }

        // check for no resource triggers
        if (!topic.ResourceTriggers.Any())
        {
            // remove from all resources
            foreach (IVersionedResourceStore rs in _store.Values)
            {
                rs.RemoveExecutableSubscriptionTopic(topic.Url);
            }

            // if we cannot execute, fail the update
            return false;
        }

        bool canExecute = false;

        // loop over all resources to account for a topic changing resources
        foreach ((string resourceName, IVersionedResourceStore rs) in _store)
        {
            bool executesOnResource = false;

            if (!topic.ResourceTriggers.ContainsKey(resourceName))
            {
                if (priorExisted)
                {
                    rs.RemoveExecutableSubscriptionTopic(topic.Url);
                }
                continue;
            }

            List<ExecutableSubscriptionInfo.InteractionOnlyTrigger> interactionTriggers = new();
            List<ExecutableSubscriptionInfo.CompiledFhirPathTrigger> fhirPathTriggers = new();
            List<ExecutableSubscriptionInfo.CompiledQueryTrigger> queryTriggers = new();
            ParsedResultParameters? resultParameters = null;

            string[] keys = [resourceName, "*", "Resource"];

            foreach (string key in keys)
            {
                // TODO: Make sure to reduce full resource URI down to stub (e.g., not http://hl7.org/fhir/StructureDefinition/Patient)
                // TODO: Need to check event triggers once they are added
                if (!topic.ResourceTriggers.TryGetValue(key, out List<ParsedSubscriptionTopic.ResourceTrigger>? rts))
                {
                    continue;
                }

                // build our trigger definitions
                foreach (ParsedSubscriptionTopic.ResourceTrigger rt in rts)
                {
                    bool onCreate = rt.OnCreate;
                    bool onUpdate = rt.OnUpdate;
                    bool onDelete = rt.OnDelete;

                    // not filled out means trigger on any
                    if ((!onCreate) && (!onUpdate) && (!onDelete))
                    {
                        onCreate = true;
                        onUpdate = true;
                        onDelete = true;
                    }

                    // prefer FHIRPath if present
                    if (!string.IsNullOrEmpty(rt.FhirPathCriteria))
                    {
                        fhirPathTriggers.Add(new(
                            onCreate,
                            onUpdate,
                            onDelete,
                            CompileFhirPathCriteria(rt.FhirPathCriteria)));

                        canExecute = true;
                        executesOnResource = true;

                        continue;
                    }

                    // for query-based criteria
                    if ((!string.IsNullOrEmpty(rt.QueryPrevious)) || (!string.IsNullOrEmpty(rt.QueryCurrent)))
                    {
                        ParsedSearchParameter[] previousTest = string.IsNullOrEmpty(rt.QueryPrevious)
                            ? []
                            : ParsedSearchParameter.Parse(rt.QueryPrevious, this, rs, resourceName);

                        ParsedSearchParameter[] currentTest = string.IsNullOrEmpty(rt.QueryCurrent)
                            ? []
                            : ParsedSearchParameter.Parse(rt.QueryCurrent, this, rs, resourceName);

                        queryTriggers.Add(new(
                            onCreate,
                            onUpdate,
                            onDelete,
                            previousTest,
                            rt.CreateAutoFail,
                            rt.CreateAutoPass,
                            currentTest,
                            rt.DeleteAutoFail,
                            rt.DeleteAutoPass,
                            rt.RequireBothQueries));

                        canExecute = true;
                        executesOnResource = true;

                        continue;
                    }

                    // add triggers that do not have inherent filters beyond interactions
                    if (onCreate || onUpdate || onDelete)
                    {
                        interactionTriggers.Add(new(
                            onCreate,
                            onUpdate,
                            onDelete));

                        canExecute = true;
                        executesOnResource = true;

                        continue;
                    }
                }

                // build our inclusions
                if (topic.NotificationShapes.ContainsKey(key) &&
                    topic.NotificationShapes[key].Any())
                {
                    string includes = string.Empty;
                    string reverseIncludes = string.Empty;

                    // TODO: use first matching shape for now
                    ParsedSubscriptionTopic.NotificationShape shape = topic.NotificationShapes[key].First();

                    if (shape.Includes?.Any() ?? false)
                    {
                        includes = string.Join('&', shape.Includes);
                    }

                    if (shape.ReverseIncludes?.Any() ?? false)
                    {
                        reverseIncludes = string.Join('&', shape.ReverseIncludes);
                    }

                    if (string.IsNullOrEmpty(includes) && string.IsNullOrEmpty(reverseIncludes))
                    {
                        resultParameters = null;
                    }
                    else if (string.IsNullOrEmpty(includes))
                    {
                        resultParameters = new(reverseIncludes, this, rs, resourceName);
                    }
                    else if (string.IsNullOrEmpty(reverseIncludes))
                    {
                        resultParameters = new(includes, this, rs, resourceName);
                    }
                    else
                    {
                        resultParameters = new(includes + "&" + reverseIncludes, this, rs, resourceName);
                    }
                }

                // either update or remove this topic from this resource
                if (executesOnResource)
                {
                    // update the executable definition for the current resource
                    rs.SetExecutableSubscriptionTopic(
                        topic.Url,
                        interactionTriggers,
                        fhirPathTriggers,
                        queryTriggers,
                        resultParameters);
                }
                else
                {
                    rs.RemoveExecutableSubscriptionTopic(topic.Url);
                }
            }
        }

        //RegisterSubscriptionsChanged();

        return canExecute;
    }

    /// <summary>Gets subscription event count.</summary>
    /// <param name="subscriptionId">Identifier for the subscription.</param>
    /// <param name="increment">     True to increment.</param>
    /// <returns>The subscription event count.</returns>
    public long GetSubscriptionEventCount(string subscriptionId, bool increment)
    {
        using MutationScope mutation = BeginMutation();
        List<SubscriptionChangedEventArgs> changes = [];
        List<string> diagnostics = [];
        long count = 0;
        lock (SubscriptionLifecycleLock)
        {
            if (_subscriptions.TryGetValue(subscriptionId, out ParsedSubscription? subscription))
            {
                DateTimeOffset now = _clock.GetUtcNow();
                NormalizeSubscriptionLocked(subscription, now, changes, diagnostics);
                count = increment && !_lifecycleStopped &&
                    SubscriptionLifecyclePolicy.CanGenerateEvents(subscription.CurrentStatus, subscription.ExpirationTicks, now)
                    ? subscription.IncrementEventCount() : subscription.CurrentEventCount;
            }
        }
        PublishSubscriptionChanges(changes, diagnostics);
        return count;
    }

    /// <summary>Registers the subscriptions changed.</summary>
    /// <param name="subscription"> The subscription.</param>
    /// <param name="removed">      (Optional) True if removed.</param>
    /// <param name="sendHandshake">(Optional) True to send handshake.</param>
    public void RegisterSubscriptionsChanged(
        ParsedSubscription? subscription,
        bool removed = false,
        bool sendHandshake = false)
    {
        using MutationScope mutation = BeginMutation();
        List<SubscriptionChangedEventArgs> changes = [];
        List<string> diagnostics = [];
        lock (SubscriptionLifecycleLock)
        {
            if (!_lifecycleStopped && subscription is not null &&
                _subscriptions.TryGetValue(subscription.Id, out ParsedSubscription? current) &&
                ReferenceEquals(current, subscription))
            {
                NormalizeSubscriptionLocked(subscription, _clock.GetUtcNow(), changes, diagnostics);
                changes.Add(new()
                {
                    Tenant = _config,
                    ChangedSubscription = removed ? null : subscription,
                    RemovedSubscriptionId = removed ? subscription.Id : null,
                    Revision = subscription.Revision,
                    SendHandshake = !removed && sendHandshake && subscription.CurrentStatus == "requested",
                });
            }
        }
        PublishSubscriptionChanges(changes, diagnostics);
    }

    /// <summary>Change subscription status.</summary>
    /// <param name="id">    The identifier.</param>
    /// <param name="status">The status.</param>
    public void ChangeSubscriptionStatus(string id, string status)
    {
        using MutationScope mutation = BeginMutation();
        List<SubscriptionChangedEventArgs> changes = [];
        List<string> diagnostics = [];
        lock (SubscriptionLifecycleLock)
        {
            if (_subscriptions.TryGetValue(id, out ParsedSubscription? subscription))
            {
                ChangeSubscriptionStatusLocked(subscription, status, changes, diagnostics);
            }
        }
        PublishSubscriptionChanges(changes, diagnostics);
    }

    /// <summary>Registers the event.</summary>
    /// <param name="subscriptionId">   Identifier for the subscription.</param>
    /// <param name="subscriptionEvent">The subscription event.</param>
    public void RegisterSendEvent(string subscriptionId, SubscriptionEvent subscriptionEvent)
    {
        using MutationScope mutation = BeginMutation();
        List<SubscriptionChangedEventArgs> changes = [];
        List<string> diagnostics = [];
        SubscriptionSendEventArgs? send = null;
        lock (SubscriptionLifecycleLock)
        {
            if (!_lifecycleStopped && _subscriptions.TryGetValue(subscriptionId, out ParsedSubscription? subscription))
            {
                DateTimeOffset now = _clock.GetUtcNow();
                NormalizeSubscriptionLocked(subscription, now, changes, diagnostics);
                if (SubscriptionLifecyclePolicy.CanGenerateEvents(subscription.CurrentStatus, subscription.ExpirationTicks, now))
                {
                    subscription.RegisterEvent(subscriptionEvent);
                    send = SendArgumentsLocked(subscription, subscriptionEvent);
                }
            }
        }
        PublishSubscriptionChanges(changes, diagnostics);
        if (send is not null)
        {
            AfterMutation(nameof(OnSubscriptionSendEvent), () => OnSubscriptionSendEvent?.Invoke(this, send));
        }
    }

    /// <summary>Adds a subscription error.</summary>
    /// <param name="id">          The subscription id.</param>
    /// <param name="errorMessage">Message describing the error.</param>
    public void RegisterError(string id, string errorMessage)
    {
        using MutationScope mutation = BeginMutation();
        string? diagnostic = null;
        lock (SubscriptionLifecycleLock)
        {
            if (!_lifecycleStopped && _subscriptions.TryGetValue(id, out ParsedSubscription? subscription))
            {
                diagnostic = RecordSubscriptionErrorLocked(subscription, errorMessage);
            }
        }
        if (diagnostic is not null)
        {
            AfterMutation("SubscriptionDiagnostic", () => _subscriptionDiagnosticWriter(diagnostic), diagnostic: true);
        }
    }

    /// <summary>Registers the received subscription changed.</summary>
    /// <param name="subscriptionReference">  The subscription reference.</param>
    /// <param name="cachedNotificationCount">Number of cached notifications.</param>
    /// <param name="removed">                True if removed.</param>
    public void RegisterReceivedSubscriptionChanged(
        string subscriptionReference,
        int cachedNotificationCount,
        bool removed)
    {
        EventHandler<ReceivedSubscriptionChangedEventArgs>? handler = OnReceivedSubscriptionChanged;

        if (handler is not null)
        {
            handler(this, new()
            {
                Tenant = _config,
                SubscriptionReference = subscriptionReference,
                CurrentBundleCount = cachedNotificationCount,
                Removed = removed,
            });
        }
    }

    /// <summary>Registers the received notification.</summary>
    /// <param name="bundleId">Identifier for the bundle.</param>
    /// <param name="status">  The parsed SubscriptionStatus information from the notification.</param>
    public void RegisterReceivedNotification(string bundleId, ParsedSubscriptionStatus status)
    {
        status = status.DetachedCopy();
        lock (_receiptGate)
        {
            if (_receiptsStopped || status.ProcessedDateTime.UtcTicks <= _clock.GetUtcNow().UtcTicks - _receivedNotificationWindowTicks)
            {
                return;
            }

            _receiptTimer ??= _clock.CreateTimer(CheckReceivedNotificationUsage, null, TimeSpan.FromSeconds(30), TimeSpan.FromSeconds(30));
            if (!_receivedNotifications.TryGetValue(status.SubscriptionReference, out List<ParsedSubscriptionStatus>? entries))
            {
                _receivedNotifications.Add(status.SubscriptionReference, entries = []);
            }
            entries.Add(status);
        }

        EventHandler<ReceivedSubscriptionEventArgs>? handler = OnReceivedSubscriptionEvent;

        if (handler is not null)
        {
            handler(this, new()
            {
                Tenant = _config,
                BundleId = bundleId,
                Status = status,
            });
        }
    }

    /// <summary>
    /// Serialize one or more subscription events into the desired format and content level.
    /// </summary>
    /// <param name="subscriptionId">  The subscription id of the subscription the events belong to.</param>
    /// <param name="eventNumbers">    One or more event numbers to include.</param>
    /// <param name="notificationType">Type of notification (e.g., 'notification-event')</param>
    /// <param name="pretty">          If the output should be 'pretty' formatted.</param>
    /// <param name="contentType">     Override for the content type specified in the subscription.</param>
    /// <param name="contentLevel">    Override for the content level specified in the subscription.</param>
    /// <returns></returns>
    public string SerializeSubscriptionEvents(
        string subscriptionId,
        IEnumerable<long> eventNumbers,
        string notificationType,
        bool pretty,
        string contentType = "",
        string contentLevel = "")
    {
        (Bundle? bundle, string subscriptionContentType) = BuildSubscriptionEvents(
            subscriptionId, eventNumbers, notificationType, contentLevel, true);
        if (bundle is not null)
        {
            string serialized = SerializationUtils.SerializeFhir(
                bundle,
                string.IsNullOrEmpty(contentType) ? subscriptionContentType : contentType,
                pretty,
                string.Empty);

            return serialized;
        }

        return string.Empty;
    }

    /// <summary>Attempts to serialize to subscription.</summary>
    /// <param name="subscriptionInfo">Information describing the subscription.</param>
    /// <param name="serialized">      [out] The serialized.</param>
    /// <param name="pretty">          If the output should be 'pretty' formatted.</param>
    /// <param name="destFormat">      (Optional) Destination format.</param>
    /// <returns>True if it succeeds, false if it fails.</returns>
    public bool TrySerializeToSubscription(
        ParsedSubscription subscriptionInfo,
        out string serialized,
        bool pretty,
        string destFormat = "application/fhir+json")
    {
        if (!_subscriptionConverter.TryParse(subscriptionInfo, out Hl7.Fhir.Model.Subscription subscription))
        {
            serialized = string.Empty;
            return false;
        }

        if (string.IsNullOrEmpty(destFormat))
        {
            destFormat = "application/fhir+json";
        }

        serialized = SerializationUtils.SerializeFhir(subscription, destFormat, pretty);
        return true;
    }

    /// <summary>Attempts to serialize to subscription.</summary>
    /// <param name="parsed">      Information describing the subscription.</param>
    /// <param name="subscription">[out] The serialized.</param>
    /// <returns>True if it succeeds, false if it fails.</returns>
    public bool TryGetSubscription(
        ParsedSubscription parsed,
        out object? subscription)
    {
        if (_subscriptionConverter.TryParse(parsed, out Hl7.Fhir.Model.Subscription s))
        {
            subscription = s;
            return true;
        }

        subscription = null;
        return false;
    }

    /// <summary>Bundle for subscription events.</summary>
    /// <param name="subscriptionId">  Identifier for the subscription.</param>
    /// <param name="eventNumbers">    One or more event numbers to include.</param>
    /// <param name="notificationType">Type of notification (e.g., 'notification-event')</param>
    /// <param name="contentLevel">    (Optional) Override for the content level specified in the
    ///  subscription.</param>
    /// <param name="allowEmptySelectionFallback">
    /// (Optional) Whether an empty selection uses the legacy all-events or last-event default.
    /// </param>
    /// <returns>A Bundle?</returns>
    public Bundle? BundleForSubscriptionEvents(
        string subscriptionId,
        IEnumerable<long> eventNumbers,
        string notificationType,
        string contentLevel = "",
        bool allowEmptySelectionFallback = true)
    {
        return BuildSubscriptionEvents(subscriptionId, eventNumbers, notificationType,
            contentLevel, allowEmptySelectionFallback).Bundle;
    }

    /// <summary>Parse notification bundle.</summary>
    /// <param name="bundle">The bundle.</param>
    /// <returns>A ParsedSubscriptionStatus?</returns>
    public ParsedSubscriptionStatus? ParseNotificationBundle(
        Bundle bundle)
    {
        if ((!bundle.Entry.Any()) ||
            (bundle.Entry.First().Resource is null))
        {
            return null;
        }

        if ((bundle.Entry.FirstOrDefault()?.Resource is not Resource r) ||
            (!_subscriptionConverter.TryParse(r, bundle.Id ?? string.Empty, out ParsedSubscriptionStatus status)))

        {
            return null;
        }

        return status.DetachedCopy(_clock.GetUtcNow());
    }

    /// <summary>Status for subscription.</summary>
    /// <param name="subscriptionId">  Identifier for the subscription.</param>
    /// <param name="notificationType">Type of notification (e.g., 'notification-event')</param>
    /// <returns>A Hl7.Fhir.Model.Resource?</returns>
    public Hl7.Fhir.Model.Resource? StatusForSubscription(
        string subscriptionId,
        string notificationType)
    {
        return SubscriptionStatusSnapshots(notificationType).FirstOrDefault(snapshot => snapshot.Id == subscriptionId).Resource;
    }

    /// <summary>Process the subscription.</summary>
    /// <param name="subscription">The subscription.</param>
    /// <param name="remove">      (Optional) True to remove.</param>
    /// <returns>True if it succeeds, false if it fails.</returns>
    public bool StoreProcessSubscription(ParsedSubscription subscription, bool remove = false)
    {
        using MutationScope mutation = BeginMutation();
        List<SubscriptionChangedEventArgs> changes = [];
        List<string> diagnostics = [];
        bool result;
        lock (SubscriptionLifecycleLock)
        {
            result = CommitSubscriptionLocked(subscription, null, remove, changes, diagnostics);
        }
        PublishSubscriptionChanges(changes, diagnostics);
        return result;
    }

    private bool InstallSubscriptionBindingsLocked(ParsedSubscription subscription, List<string> diagnostics)
    {
        // check to see if we have this topic
        if (!_topics.ContainsKey(subscription.TopicUrl))
        {
            if (_loadState == LoadStateCodes.Read)
            {
                if (!_loadReprocess!.TryGetValue("Subscription", out List<object>? reprocess))
                {
                    reprocess = [];
                    _loadReprocess.Add("Subscription", reprocess);
                }

                reprocess.Add(subscription);
            }

            return false;
        }

        if (!SubscriptionLifecyclePolicy.CanGenerateEvents(subscription.CurrentStatus, subscription.ExpirationTicks, _clock.GetUtcNow()))
        {
            return true;
        }

        ParsedSubscriptionTopic topic = _topics[subscription.TopicUrl];

        // loop over all resources to account for a topic changing resources
        foreach ((string resourceName, IVersionedResourceStore rs) in _store)
        {
            if (!topic.ResourceTriggers.ContainsKey(resourceName))
            {
                continue;
            }

            if (!subscription.Filters.ContainsKey(resourceName) &&
                !subscription.Filters.ContainsKey("*") &&
                !subscription.Filters.ContainsKey("Resource"))
            {
                // add an empty filter record so the engine knows about the subscription
                rs.SetExecutableSubscription(subscription.TopicUrl, subscription.Id, subscription.Revision, new());
                continue;
            }

            List<ParsedSearchParameter> parsedFilters = new();

            string[] keys = [resourceName, "*", "Resource"];

            foreach (string key in keys)
            {
                if (!subscription.Filters.TryGetValue(key, out List<ParsedSubscription.SubscriptionFilter>? subscriptionFilter))
                {
                    continue;
                }

                foreach (ParsedSubscription.SubscriptionFilter filter in subscriptionFilter)
                {
                    // TODO: check support for chained parameters in filters

                    // TODO: validate this is working for generic parameters (e.g., _id)

                    // TODO: support inline-defined parameters
                    if (!rs.TryGetSearchParamDefinition(filter.Name, out SearchParamDefinition? spd))
                    {
                        diagnostics.Add($"Cannot apply filter with no search parameter definition {resourceName}?{filter.Name}");
                        continue;
                    }

                    SearchModifierCodes modifierCode = SearchModifierCodes.None;

                    if (!string.IsNullOrEmpty(filter.Modifier))
                    {
                        if (!Enum.TryParse(filter.Modifier, true, out modifierCode))
                        {
                            diagnostics.Add($"Ignoring unknown modifier: {resourceName}?{filter.Name}:{filter.Modifier}");
                        }
                    }

                    ParsedSearchParameter sp = new(
                        this,
                        rs,
                        key.Equals("*") ? "Resource" : key,
                        filter.Name,
                        filter.Modifier,
                        modifierCode,
                        string.IsNullOrEmpty(filter.Comparator) ? filter.Value : filter.Comparator + filter.Value,
                        spd);

                    parsedFilters.Add(sp);
                }

                rs.SetExecutableSubscription(subscription.TopicUrl, subscription.Id, subscription.Revision, parsedFilters);
            }
        }

        return true;
    }

    /// <summary>Perform a FHIR System-level operation.</summary>
    /// <param name="ctx">     The request context.</param>
    /// <param name="response">[out] The response data.</param>
    /// <returns>True if it succeeds, false if it fails.</returns>
    public bool SystemOperation(
        FhirRequestContext ctx,
        out FhirResponseContext response)
    {
        bool success = DoSystemOperation(
            ctx,
            out FhirResponseContext resp);

        string sr = resp.SerializedResource.Length > 0 ? resp.SerializedResource :
            resp.Resource is null ? string.Empty : SerializationUtils.SerializeFhir((Resource)resp.Resource, ctx.DestinationFormat, ctx.SerializePretty);
        string so = resp.Outcome is null ? string.Empty : SerializationUtils.SerializeFhir((Resource)resp.Outcome, ctx.DestinationFormat, ctx.SerializePretty);

        response = resp with
        {
            MimeType = ctx.DestinationFormat,
            SerializedResource = sr,
            SerializedOutcome = so,
        };

        return success;
    }

    /// <summary>Executes the system-level operation.</summary>
    /// <param name="ctx">            The request context.</param>
    /// <param name="response">[out] The response data.</param>
    /// <returns>A HttpStatusCode.</returns>
    internal bool DoSystemOperation(
        FhirRequestContext ctx,
        out FhirResponseContext response)
    {
        if (!_operations.TryGetValue(ctx.OperationName, out IFhirOperation? op))
        {
            response = new()
            {
                Outcome = SerializationUtils.BuildOutcomeForRequest(
                    HttpStatusCode.NotFound,
                    $"Operation {ctx.OperationName} does not have an executable implementation on this server."),
                StatusCode = HttpStatusCode.NotFound,
            };
            return false;
        }

        if (!op.AllowSystemLevel)
        {
            response = new()
            {
                Outcome = SerializationUtils.BuildOutcomeForRequest(
                    HttpStatusCode.UnprocessableEntity,
                    $"Operation {ctx.OperationName} does not allow system-level execution.",
                    OperationOutcome.IssueType.NotSupported),
                StatusCode = HttpStatusCode.UnprocessableEntity,
            };
            return false;
        }

        if (ctx.OperationName.Equals("$validate", StringComparison.Ordinal) &&
            ctx.HttpMethod.Equals("GET", StringComparison.Ordinal))
        {
            response = new()
            {
                Outcome = SerializationUtils.BuildOutcomeForRequest(
                    HttpStatusCode.MethodNotAllowed,
                    "$validate only supports POST; GET is not allowed.",
                    OperationOutcome.IssueType.NotSupported),
                StatusCode = HttpStatusCode.MethodNotAllowed,
            };
            return false;
        }

        Resource? r = null;

        if (ctx.SourceObject is not null)
        {
            if (ctx.SourceObject is Resource resource)
            {
                r = resource;
            }
            else if (!op.AcceptsNonFhir)
            {
                response = new()
                {
                    Outcome = SerializationUtils.BuildOutcomeForRequest(
                        HttpStatusCode.UnsupportedMediaType,
                        $"Operation {ctx.OperationName} does not consume non-FHIR content.",
                        OperationOutcome.IssueType.Invalid),
                    StatusCode = HttpStatusCode.UnsupportedMediaType,
                };
                return false;
            }
        }
        else if (!string.IsNullOrEmpty(ctx.SourceContent))
        {
            // $validate keeps the partial instance and reports its parse issues itself.
            HttpStatusCode deserializeSc = ctx.OperationName.Equals("$validate", StringComparison.Ordinal)
                ? ValidationParsing.TryDeserializeForValidation(ctx.SourceContent, ctx.SourceFormat, out r, out string exMessage)
                : SerializationUtils.TryDeserializeFhir(ctx.SourceContent, ctx.SourceFormat, out r, out exMessage);

            if ((!deserializeSc.IsSuccessful()) &&
                (!op.AcceptsNonFhir))
            {
                response = new()
                {
                    Outcome = SerializationUtils.BuildOutcomeForRequest(
                        HttpStatusCode.UnsupportedMediaType,
                        string.IsNullOrEmpty(exMessage)
                            ? $"Operation {ctx.OperationName} does not consume non-FHIR content."
                            : $"Operation {ctx.OperationName} does not consume non-FHIR content.\n\nError:\n{exMessage}",
                        OperationOutcome.IssueType.Invalid),
                    StatusCode = HttpStatusCode.UnsupportedMediaType,
                };
                return false;
            }
        }

        IFhirInteractionHook[] hooks = GetHooks(ctx.ResourceType, Common.StoreInteractionCodes.SystemOperation);
        foreach (IFhirInteractionHook hook in hooks)
        {
            if (!hook.HookRequestStates.Contains(Common.HookRequestStateCodes.Pre))
            {
                continue;
            }

            _ = hook.DoInteractionHook(
                ctx,
                this,
                null,
                null,
                out FhirResponseContext hr);

            // check for the hook indicating processing is complete
            if (hr.StatusCode is not null)
            {
                response = hr;
                return true;
            }

            // if the hook modified the content resource, use that moving forward
            if (hr.Resource is not null)
            {
                r = (Resource)hr.Resource;
            }
        }

        bool success = op.DoOperation(
            ctx,
            this,
            null,
            null,
            r,
            out FhirResponseContext opResponse);

        if ((opResponse.Resource is not null) &&
            (opResponse.Resource is Resource))
        {
            r = (Resource)opResponse.Resource;
        }

        if (hooks.Length > 0)
        {
            Resource? sForHook = (Resource?)r?.DeepCopy();

            foreach (IFhirInteractionHook hook in hooks)
            {
                if (hook.HookRequestStates.Contains(Common.HookRequestStateCodes.Post))
                {
                    _ = hook.DoInteractionHook(
                            ctx,
                            this,
                            null,
                            sForHook,
                            out FhirResponseContext hr);

                    // check for the hook indicating processing is complete
                    if (hr.StatusCode is not null)
                    {
                        response = hr;
                        return true;
                    }

                    // if the hook modified the resource, use that moving forward
                    if (hr.Resource is not null)
                    {
                        sForHook = (Resource)hr.Resource;
                        r = sForHook;
                    }
                }
            }
        }

        response = new()
        {
            Resource = r,
            SerializedResource = ReferenceEquals(r, opResponse.Resource) ? opResponse.SerializedResource : string.Empty,
            ResourceType = r?.TypeName ?? string.Empty,
            Id = r?.Id ?? string.Empty,
            Outcome = opResponse.Outcome ?? SerializationUtils.BuildOutcomeForRequest(
                opResponse.StatusCode ?? (success ? HttpStatusCode.OK : HttpStatusCode.InternalServerError),
                $"System-Level Operation {ctx.OperationName} {(success ? "succeeded" : "failed")}: {opResponse.StatusCode}"),
            StatusCode = opResponse.StatusCode ?? (success ? HttpStatusCode.OK : HttpStatusCode.InternalServerError),
        };
        return success;
    }

    /// <summary>Perform a FHIR Type-level operation.</summary>
    /// <param name="ctx">     The request context.</param>
    /// <param name="response">[out] The response data.</param>
    /// <returns>True if it succeeds, false if it fails.</returns>
    public bool TypeOperation(
        FhirRequestContext ctx,
        out FhirResponseContext response)
    {
        bool success = DoTypeOperation(
            ctx,
            out response);

        string sr = response.Resource is null ? string.Empty : SerializationUtils.SerializeFhir((Resource)response.Resource, ctx.DestinationFormat, ctx.SerializePretty);
        string so = response.Outcome is null ? string.Empty : SerializationUtils.SerializeFhir((Resource)response.Outcome, ctx.DestinationFormat, ctx.SerializePretty);

        response = response with
        {
            MimeType = ctx.DestinationFormat,
            SerializedResource = sr,
            SerializedOutcome = so,
        };

        return success;
    }

    /// <summary>Executes the type operation.</summary>
    /// <param name="ctx">     The request context.</param>
    /// <param name="response">[out] The response data.</param>
    /// <returns>True if it succeeds, false if it fails.</returns>
    internal bool DoTypeOperation(
        FhirRequestContext ctx,
        out FhirResponseContext response)
    {
        // An operation defined for every resource type (e.g., $validate) can run at the type level
        // for a resource type that has no REST store (e.g., Parameters); 'rs' is then null.
        if (!_store.TryGetValue(ctx.ResourceType, out IVersionedResourceStore? rs) &&
            !IsAnyTypeOperation(ctx.ResourceType, ctx.OperationName))
        {
            response = new()
            {
                Outcome = SerializationUtils.BuildOutcomeForRequest(
                    HttpStatusCode.NotFound,
                    $"Resource type {ctx.ResourceType} does not exist on this server.",
                    OperationOutcome.IssueType.NotSupported),
                StatusCode = HttpStatusCode.NotFound,
            };
            return false;
        }

        if (!_operations.ContainsKey(ctx.OperationName))
        {
            response = new()
            {
                Outcome = SerializationUtils.BuildOutcomeForRequest(
                    HttpStatusCode.NotFound,
                    $"Operation {ctx.OperationName} does not have an executable implementation on this server."),
                StatusCode = HttpStatusCode.NotFound,
            };
            return false;
        }

        switch (ctx.Interaction)
        {
            case Common.StoreInteractionCodes.CompartmentSearch:
                response = new()
                {
                    Outcome = SerializationUtils.BuildOutcomeForRequest(
                        HttpStatusCode.NotFound,
                        $"Compartment operations are not supported."),
                    StatusCode = HttpStatusCode.NotFound,
                };
                return false;
            default:
                break;
        }


        IFhirOperation op = _operations[ctx.OperationName];

        if (!op.AllowResourceLevel)
        {
            response = new()
            {
                Outcome = SerializationUtils.BuildOutcomeForRequest(
                    HttpStatusCode.UnprocessableEntity,
                    $"Operation {ctx.OperationName} does not allow type-level execution.",
                    OperationOutcome.IssueType.NotSupported),
                StatusCode = HttpStatusCode.UnprocessableEntity,
            };
            return false;
        }

        if (op.SupportedResources.Any() && (!op.SupportedResources.Contains(ctx.ResourceType)))
        {
            response = new()
            {
                Outcome = SerializationUtils.BuildOutcomeForRequest(
                    HttpStatusCode.UnprocessableEntity,
                    $"Operation {ctx.OperationName} is not defined for resource: {ctx.ResourceType}.",
                    OperationOutcome.IssueType.NotSupported),
                StatusCode = HttpStatusCode.UnprocessableEntity,
            };
            return false;
        }

        if (ctx.OperationName.Equals("$validate", StringComparison.Ordinal) &&
            ctx.HttpMethod.Equals("GET", StringComparison.Ordinal))
        {
            response = new()
            {
                Outcome = SerializationUtils.BuildOutcomeForRequest(
                    HttpStatusCode.MethodNotAllowed,
                    "$validate only supports POST; GET is not allowed.",
                    OperationOutcome.IssueType.NotSupported),
                StatusCode = HttpStatusCode.MethodNotAllowed,
            };
            return false;
        }

        Resource? r = null;

        if (ctx.SourceObject is not null)
        {
            if (ctx.SourceObject is Resource resource)
            {
                r = resource;
            }
            else if (!op.AcceptsNonFhir)
            {
                response = new()
                {
                    Outcome = SerializationUtils.BuildOutcomeForRequest(
                        HttpStatusCode.UnsupportedMediaType,
                        $"Operation {ctx.OperationName} does not consume non-FHIR content.",
                        OperationOutcome.IssueType.Invalid),
                    StatusCode = HttpStatusCode.UnsupportedMediaType,
                };
                return false;
            }
        }
        else if (!string.IsNullOrEmpty(ctx.SourceContent))
        {
            // $validate keeps the partial instance and reports its parse issues itself.
            HttpStatusCode deserializeSc = ctx.OperationName.Equals("$validate", StringComparison.Ordinal)
                ? ValidationParsing.TryDeserializeForValidation(ctx.SourceContent, ctx.SourceFormat, out r, out string exMessage)
                : SerializationUtils.TryDeserializeFhir(ctx.SourceContent, ctx.SourceFormat, out r, out exMessage);

            if ((!deserializeSc.IsSuccessful()) &&
                (!op.AcceptsNonFhir))
            {
                response = new()
                {
                    Outcome = SerializationUtils.BuildOutcomeForRequest(
                        HttpStatusCode.UnsupportedMediaType,
                        string.IsNullOrEmpty(exMessage)
                            ? $"Operation {ctx.OperationName} does not consume non-FHIR content."
                            : $"Operation {ctx.OperationName} does not consume non-FHIR content.\n\nError:\n{exMessage}",
                        OperationOutcome.IssueType.Invalid),
                    StatusCode = HttpStatusCode.UnsupportedMediaType,
                };
                return false;
            }
        }

        IFhirInteractionHook[] hooks = GetHooks(ctx.ResourceType, Common.StoreInteractionCodes.TypeOperation);
        foreach (IFhirInteractionHook hook in hooks)
        {
            if (!hook.HookRequestStates.Contains(Common.HookRequestStateCodes.Pre))
            {
                continue;
            }

            _ = hook.DoInteractionHook(
                ctx,
                this,
                rs,
                r,
                out FhirResponseContext hr);

            // check for the hook indicating processing is complete
            if (hr.StatusCode is not null)
            {
                response = hr;
                return true;
            }

            // if the hook modified the resource, use that moving forward
            if (hr.Resource is not null)
            {
                r = (Resource)hr.Resource;
            }
        }

        bool success = op.DoOperation(
            ctx,
            this,
            rs,
            null,
            r,
            out FhirResponseContext opResponse);

        if ((opResponse.Resource is not null) &&
            (opResponse.Resource is Resource responseResource))
        {
            r = responseResource;
        }

        if (hooks.Length > 0)
        {
            Resource? sForHook = (Resource?)r?.DeepCopy();

            foreach (IFhirInteractionHook hook in hooks)
            {
                if (hook.HookRequestStates.Contains(Common.HookRequestStateCodes.Post))
                {
                    _ = hook.DoInteractionHook(
                            ctx,
                            this,
                            rs,
                            sForHook,
                            out FhirResponseContext hr);

                    // check for the hook indicating processing is complete
                    if (hr.StatusCode is not null)
                    {
                        response = hr;
                        return true;
                    }

                    // if the hook modified the resource, use that moving forward
                    if (hr.Resource is not null)
                    {
                        sForHook = (Resource)hr.Resource;
                        r = sForHook;
                    }
                }
            }
        }

        response = new()
        {
            Resource = r,
            ResourceType = r?.TypeName ?? string.Empty,
            Id = r?.Id ?? string.Empty,
            Outcome = opResponse.Outcome ?? SerializationUtils.BuildOutcomeForRequest(
                opResponse.StatusCode ?? (success ? HttpStatusCode.OK : HttpStatusCode.InternalServerError),
                $"Type-Level Operation {ctx.ResourceType}/{ctx.OperationName} {(success ? "succeeded" : "failed")}: {opResponse.StatusCode}"),
            StatusCode = opResponse.StatusCode ?? (success ? HttpStatusCode.OK : HttpStatusCode.InternalServerError),
        };
        return success;
    }

    /// <summary>Performa FHIR Instance-level operation.</summary>
    /// <param name="ctx">     The request context.</param>
    /// <param name="response">[out] The response data.</param>
    /// <returns>True if it succeeds, false if it fails.</returns>
    public bool InstanceOperation(
        FhirRequestContext ctx,
        out FhirResponseContext response)
    {
        bool success = DoInstanceOperation(
            ctx,
            out response);

        string sr = response.Resource is null ? string.Empty : SerializationUtils.SerializeFhir((Resource)response.Resource, ctx.DestinationFormat, ctx.SerializePretty);
        string so = response.Outcome is null ? string.Empty : SerializationUtils.SerializeFhir((Resource)response.Outcome, ctx.DestinationFormat, ctx.SerializePretty);

        response = response with
        {
            MimeType = ctx.DestinationFormat,
            SerializedResource = sr,
            SerializedOutcome = so,
        };

        return success;
    }

    /// <summary>Executes the instance operation.</summary>
    /// <param name="ctx">     The request context.</param>
    /// <param name="response">[out] The response data.</param>
    /// <returns>True if it succeeds, false if it fails.</returns>
    internal bool DoInstanceOperation(
        FhirRequestContext ctx,
        out FhirResponseContext response)
    {
        if (!_store.TryGetValue(ctx.ResourceType, out IVersionedResourceStore? rs))
        {
            response = new()
            {
                Outcome = SerializationUtils.BuildOutcomeForRequest(
                    HttpStatusCode.NotFound,
                    $"Resource type {ctx.ResourceType} does not exist on this server.",
                    OperationOutcome.IssueType.NotSupported),
                StatusCode = HttpStatusCode.NotFound,
            };
            return false;
        }

        if (string.IsNullOrEmpty(ctx.Id) ||
            !((IReadOnlyDictionary<string, Resource>)rs).ContainsKey(ctx.Id))
        {
            response = new()
            {
                Outcome = SerializationUtils.BuildOutcomeForRequest(
                    HttpStatusCode.NotFound,
                    $"Instance {ctx.ResourceType}/{ctx.Id} does not exist on this server."),
                StatusCode = HttpStatusCode.NotFound,
            };
            return false;
        }

        if (!_operations.ContainsKey(ctx.OperationName))
        {
            response = new()
            {
                Outcome = SerializationUtils.BuildOutcomeForRequest(
                    HttpStatusCode.NotFound,
                    $"Operation {ctx.OperationName} does not have an executable implementation on this server."),
                StatusCode = HttpStatusCode.NotFound,
            };
            return false;
        }

        IFhirOperation op = _operations[ctx.OperationName];

        if (!op.AllowInstanceLevel)
        {
            response = new()
            {
                Outcome = SerializationUtils.BuildOutcomeForRequest(
                    HttpStatusCode.UnprocessableEntity,
                    $"Operation {ctx.OperationName} does not allow instance-level execution.",
                    OperationOutcome.IssueType.NotSupported),
                StatusCode = HttpStatusCode.UnprocessableEntity,
            };
            return false;
        }

        if (op.SupportedResources.Any() && (!op.SupportedResources.Contains(ctx.ResourceType)))
        {
            response = new()
            {
                Outcome = SerializationUtils.BuildOutcomeForRequest(
                    HttpStatusCode.UnprocessableEntity,
                    $"Operation {ctx.OperationName} is not defined for resource: {ctx.ResourceType}.",
                    OperationOutcome.IssueType.NotSupported),
                StatusCode = HttpStatusCode.UnprocessableEntity,
            };
            return false;
        }

        if (ctx.OperationName.Equals("$validate", StringComparison.Ordinal) &&
            ctx.HttpMethod.Equals("GET", StringComparison.Ordinal))
        {
            response = new()
            {
                Outcome = SerializationUtils.BuildOutcomeForRequest(
                    HttpStatusCode.MethodNotAllowed,
                    "$validate only supports POST; GET is not allowed.",
                    OperationOutcome.IssueType.NotSupported),
                StatusCode = HttpStatusCode.MethodNotAllowed,
            };
            return false;
        }

        Resource? r = null;

        if (ctx.SourceObject is not null)
        {
            if (ctx.SourceObject is Resource)
            {
                r = ctx.SourceObject as Resource;
            }
            else if (!op.AcceptsNonFhir)
            {
                response = new()
                {
                    Outcome = SerializationUtils.BuildOutcomeForRequest(
                        HttpStatusCode.UnsupportedMediaType,
                        $"Operation {ctx.OperationName} does not consume non-FHIR content.",
                        OperationOutcome.IssueType.Invalid),
                    StatusCode = HttpStatusCode.UnsupportedMediaType,
                };
                return false;
            }
        }
        else if (!string.IsNullOrEmpty(ctx.SourceContent))
        {
            // $validate keeps the partial instance and reports its parse issues itself.
            HttpStatusCode deserializeSc = ctx.OperationName.Equals("$validate", StringComparison.Ordinal)
                ? ValidationParsing.TryDeserializeForValidation(ctx.SourceContent, ctx.SourceFormat, out r, out string exMessage)
                : SerializationUtils.TryDeserializeFhir(ctx.SourceContent, ctx.SourceFormat, out r, out exMessage);

            if ((!deserializeSc.IsSuccessful()) &&
                (!op.AcceptsNonFhir))
            {
                response = new()
                {
                    Outcome = SerializationUtils.BuildOutcomeForRequest(
                        HttpStatusCode.UnsupportedMediaType,
                        string.IsNullOrEmpty(exMessage)
                            ? $"Operation {ctx.OperationName} does not consume non-FHIR content."
                            : $"Operation {ctx.OperationName} does not consume non-FHIR content.\n\nError:\n{exMessage}",
                        OperationOutcome.IssueType.Invalid),
                    StatusCode = HttpStatusCode.UnsupportedMediaType,
                };
                return false;
            }
        }

        IFhirInteractionHook[] hooks = GetHooks(ctx.ResourceType, Common.StoreInteractionCodes.InstanceOperation);
        foreach (IFhirInteractionHook hook in hooks)
        {
            if (!hook.HookRequestStates.Contains(Common.HookRequestStateCodes.Pre))
            {
                continue;
            }

            _ = hook.DoInteractionHook(
                ctx,
                this,
                rs,
                r,
                out FhirResponseContext hr);

            // check for the hook indicating processing is complete
            if (hr.StatusCode is not null)
            {
                response = hr;
                return true;
            }

            // if the hook modified the resource, use that moving forward
            if (hr.Resource is not null)
            {
                r = (Resource)hr.Resource;
            }
        }

        Resource focusResource = ((IReadOnlyDictionary<string, Resource>)_store[ctx.ResourceType])[ctx.Id];

        bool success = op.DoOperation(
            ctx,
            this,
            rs,
            focusResource,
            r,
            out FhirResponseContext opResponse);

        if (opResponse.Resource is Resource opRes)
        {
            r = opRes;
        }

        if (hooks.Length > 0)
        {
            Resource? sForHook = (Resource?)r?.DeepCopy();

            foreach (IFhirInteractionHook hook in hooks)
            {
                if (hook.HookRequestStates.Contains(Common.HookRequestStateCodes.Post))
                {
                    _ = hook.DoInteractionHook(
                            ctx,
                            this,
                            rs,
                            sForHook,
                            out FhirResponseContext hr);

                    // check for the hook indicating processing is complete
                    if (hr.StatusCode is not null)
                    {
                        response = hr;
                        return true;
                    }

                    // if the hook modified the resource, use that moving forward
                    if (hr.Resource is not null)
                    {
                        sForHook = (Resource)hr.Resource;
                        r = sForHook;
                    }
                }
            }
        }

        response = new()
        {
            Resource = r,
            ResourceType = r?.TypeName ?? string.Empty,
            Id = r?.Id ?? string.Empty,
            Outcome = opResponse.Outcome ?? SerializationUtils.BuildOutcomeForRequest(
                opResponse.StatusCode ?? (success ? HttpStatusCode.OK : HttpStatusCode.InternalServerError),
                $"Instance-Level Operation {ctx.ResourceType}/{ctx.Id}/{ctx.OperationName} {(success ? "succeeded" : "failed")}: {opResponse.StatusCode}"),
            StatusCode = opResponse.StatusCode ?? (success ? HttpStatusCode.OK : HttpStatusCode.InternalServerError),
        };
        return success;
    }

    /// <summary>System delete.</summary>
    /// <param name="ctx">     The request context.</param>
    /// <param name="response">[out] The response data.</param>
    /// <returns>True if it succeeds, false if it fails.</returns>
    public bool SystemDelete(
        FhirRequestContext ctx,
        out FhirResponseContext response)
    {
        bool success = DoSystemDelete(
            ctx,
            out response);

        string sr = response.Resource is null ? string.Empty : SerializationUtils.SerializeFhir((Resource)response.Resource, ctx.DestinationFormat, ctx.SerializePretty);
        string so = response.Outcome is null ? string.Empty : SerializationUtils.SerializeFhir((Resource)response.Outcome, ctx.DestinationFormat, ctx.SerializePretty);

        response = response with
        {
            MimeType = ctx.DestinationFormat,
            SerializedResource = sr,
            SerializedOutcome = so,
        };

        return success;
    }

    /// <summary>Executes the system delete operation.</summary>
    /// <param name="ctx"></param>
    /// <param name="response">   [out] The response data.</param>
    /// <returns>True if it succeeds, false if it fails.</returns>
    internal bool DoSystemDelete(
        FhirRequestContext ctx,
        out FhirResponseContext response)
    {
        string[] types = System.Web.HttpUtility.ParseQueryString(ctx.UrlQuery)["_type"]?.Split(',') ?? [];
        if (!ResolveConditionalMatches(ctx, ctx.UrlQuery, types, out int count, out string matchedKey, out Resource? match,
                out FhirResponseContext searchResp))
        {
            response = new()
            {
                Outcome = searchResp.Outcome ?? SerializationUtils.BuildOutcomeForRequest(
                    HttpStatusCode.InternalServerError,
                    "System search failed"),
                StatusCode = HttpStatusCode.InternalServerError,
            };
            return false;
        }

        // we are done if there are no results found
        if (count == 0)
        {
            response = new()
            {
                Outcome = SerializationUtils.BuildOutcomeForRequest(
                    HttpStatusCode.NotFound,
                    "No matches found for system delete"),
                StatusCode = HttpStatusCode.NotFound,
            };
            return false;
        }

        // TODO(ginoc): Determine if we want to support conditional-delete-multiple
        if (count > 1)
        {
            response = new()
            {
                Outcome = SerializationUtils.BuildOutcomeForRequest(
                    HttpStatusCode.PreconditionFailed,
                    $"Too many matches found for system delete: ({count})",
                    OperationOutcome.IssueType.MultipleMatches),
                StatusCode = HttpStatusCode.PreconditionFailed,
            };
            return false;
        }

        string resourceType = match!.TypeName;
        if (!_store.TryGetValue(resourceType, out IVersionedResourceStore? rs))
        {
            response = new()
            {
                Outcome = SerializationUtils.BuildOutcomeForRequest(
                    HttpStatusCode.NotFound,
                    $"Resource type {resourceType} does not exist on this server.",
                    OperationOutcome.IssueType.NotSupported),
                StatusCode = HttpStatusCode.NotFound,
            };
            return false;
        }

        string? selectedBodyId = match.Id;
        IFhirInteractionHook[] hooks = GetHooks(ctx.ResourceType, Common.StoreInteractionCodes.SystemDeleteConditional);
        foreach (IFhirInteractionHook hook in hooks)
        {
            if (!hook.HookRequestStates.Contains(Common.HookRequestStateCodes.Pre))
            {
                continue;
            }

            _ = hook.DoInteractionHook(
                ctx,
                this,
                rs,
                match,
                out FhirResponseContext hr);

            // check for the hook indicating processing is complete
            if (hr.StatusCode is not null)
            {
                response = hr;
                return true;
            }

            // if the hook modified the resource, use that moving forward
            if (hr.Resource is not null)
            {
                match = (Resource)hr.Resource;
            }
        }

        string id = match.Id == selectedBodyId ? matchedKey : match.Id!;

        // attempt delete
        Resource? resource = rs.InstanceDelete(id, _protectedResources);

        if (hooks.Length > 0)
        {
            Resource? sForHook = (Resource?)resource?.DeepCopy();
            foreach (IFhirInteractionHook hook in hooks)
            {
                if (hook.HookRequestStates.Contains(Common.HookRequestStateCodes.Post))
                {
                    _ = hook.DoInteractionHook(
                            ctx,
                            this,
                            rs,
                            sForHook,
                            out FhirResponseContext hr);

                    // check for the hook indicating processing is complete
                    if (hr.StatusCode is not null)
                    {
                        response = hr;
                        return true;
                    }

                    // if the hook modified the resource, use that moving forward
                    if (hr.Resource is not null)
                    {
                        sForHook = (Resource)hr.Resource;
                        resource = sForHook;
                    }
                }
            }
        }

        if (resource is null)
        {
            response = new()
            {
                Outcome = SerializationUtils.BuildOutcomeForRequest(
                    HttpStatusCode.InternalServerError,
                    $"Matched delete resource {id} could not be deleted"),
                StatusCode = HttpStatusCode.InternalServerError,
            };
            return false;
        }

        response = new()
        {
            Resource = resource,
            ResourceType = resourceType,
            Id = id,
            Outcome = SerializationUtils.BuildOutcomeForRequest(HttpStatusCode.OK, $"Deleted {resourceType}/{id}"),
            StatusCode = HttpStatusCode.OK,
        };
        return true;
    }

    /// <summary>Type delete.</summary>
    /// <param name="ctx">     The request context.</param>
    /// <param name="response">[out] The serialized resource.</param>
    /// <returns>True if it succeeds, false if it fails.</returns>
    public bool TypeDelete(
        FhirRequestContext ctx,
        out FhirResponseContext response)
    {
        bool success = DoTypeDelete(
            ctx,
            out response);

        string sr = response.Resource is null
            ? string.Empty
            : SerializationUtils.SerializeFhir((Resource)response.Resource, ctx.DestinationFormat, ctx.SerializePretty);

        string so = response.Outcome is null
            ? string.Empty
            : SerializationUtils.SerializeFhir((Resource)response.Outcome, ctx.DestinationFormat, ctx.SerializePretty);

        response = response with
        {
            MimeType = ctx.DestinationFormat,
            SerializedResource = sr,
            SerializedOutcome = so,
        };

        return success;
    }

    /// <summary>Executes the type delete operation.</summary>
    /// <param name="ctx">     The request context.</param>
    /// <param name="response">[out] The response data.</param>
    /// <returns>True if it succeeds, false if it fails.</returns>
    internal bool DoTypeDelete(
        FhirRequestContext ctx,
        out FhirResponseContext response)
    {
        if (string.IsNullOrEmpty(ctx.ResourceType))
        {
            response = new()
            {
                Outcome = SerializationUtils.BuildOutcomeForRequest(
                    HttpStatusCode.BadRequest,
                    "Resource type is required for type-delete interactions",
                    OperationOutcome.IssueType.Structure),
                StatusCode = HttpStatusCode.BadRequest,
            };
            return false;
        }

        if (!_store.TryGetValue(ctx.ResourceType, out IVersionedResourceStore? rs))
        {
            response = new()
            {
                Outcome = SerializationUtils.BuildOutcomeForRequest(
                    HttpStatusCode.NotFound,
                    $"Resource type: {ctx.ResourceType} is not supported",
                    OperationOutcome.IssueType.NotSupported),
                StatusCode = HttpStatusCode.NotFound,
            };
            return false;
        }

        // A type-level (conditional) delete MUST carry real search criteria. Control/result
        // parameters (_format, _pretty, _count, ...) are not criteria; without at least one real
        // search parameter the type search would match every resource of the type, so reject the
        // request rather than deleting everything (covers both empty and control-only queries).
        if (!FhirCandle.Search.Common.QueryContainsSearchParameters(ctx.UrlQuery))
        {
            response = new()
            {
                Outcome = SerializationUtils.BuildOutcomeForRequest(
                    HttpStatusCode.BadRequest,
                    $"Type-level delete of {ctx.ResourceType} requires search criteria",
                    OperationOutcome.IssueType.Required),
                StatusCode = HttpStatusCode.BadRequest,
            };
            return false;
        }

        if (!ResolveConditionalMatches(ctx, ctx.UrlQuery, [ctx.ResourceType], out int count, out string matchedKey, out Resource? match,
                out FhirResponseContext searchResp))
        {
            response = new()
            {
                Outcome = searchResp.Outcome ?? SerializationUtils.BuildOutcomeForRequest(
                    HttpStatusCode.InternalServerError,
                    $"Type search against {ctx.ResourceType} failed"),
                StatusCode = searchResp.StatusCode ?? HttpStatusCode.InternalServerError,
            };
            return false;
        }

        // we are done if there are no results found
        if (count == 0)
        {
            response = new()
            {
                Outcome = SerializationUtils.BuildOutcomeForRequest(
                    HttpStatusCode.NotFound,
                    $"No matches found for type ({ctx.ResourceType}) delete"),
                StatusCode = HttpStatusCode.NotFound,
            };
            return false;
        }

        // TODO(ginoc): Determine if we want to support conditional-delete-multiple
        if (count > 1)
        {
            response = new()
            {
                Outcome = SerializationUtils.BuildOutcomeForRequest(
                    HttpStatusCode.PreconditionFailed,
                    $"Too many matches found for type ({ctx.ResourceType}) delete: ({count})",
                    OperationOutcome.IssueType.MultipleMatches),
                StatusCode = HttpStatusCode.PreconditionFailed,
            };
            return false;
        }

        string? selectedBodyId = match!.Id;
        IFhirInteractionHook[] hooks = GetHooks(
            ctx.ResourceType,
            [
                Common.StoreInteractionCodes.TypeDeleteConditional,
                Common.StoreInteractionCodes.TypeDeleteConditionalSingle,
                Common.StoreInteractionCodes.TypeDeleteConditionalMultiple,
            ]);
        foreach (IFhirInteractionHook hook in hooks)
        {
            if (!hook.HookRequestStates.Contains(Common.HookRequestStateCodes.Pre))
            {
                continue;
            }

            _ = hook.DoInteractionHook(
                ctx,
                this,
rs,
                match,
                out FhirResponseContext hr);

            // check for the hook indicating processing is complete
            if (hr.StatusCode is not null)
            {
                response = hr;
                return true;
            }

            // if the hook modified the resource, use that moving forward
            if (hr.Resource is not null)
            {
                match = (Resource)hr.Resource;
            }
        }

        string resourceType = match!.TypeName;
        string id = match.Id == selectedBodyId ? matchedKey : match.Id!;

        // attempt delete
        Resource? resource = rs.InstanceDelete(id, _protectedResources);

        if (hooks.Length > 0)
        {
            Resource? sForHook = (Resource?)resource?.DeepCopy();

            foreach (IFhirInteractionHook hook in hooks)
            {
                if (hook.HookRequestStates.Contains(Common.HookRequestStateCodes.Post))
                {
                    _ = hook.DoInteractionHook(
                            ctx,
                            this,
                            rs,
                            sForHook,
                            out FhirResponseContext hr);

                    // check for the hook indicating processing is complete
                    if (hr.StatusCode is not null)
                    {
                        response = hr;
                        return true;
                    }

                    // if the hook modified the resource, use that moving forward
                    if (hr.Resource is not null)
                    {
                        sForHook = (Resource)hr.Resource;
                        resource = sForHook;
                    }
                }
            }
        }

        if (resource is null)
        {
            response = new()
            {
                Outcome = SerializationUtils.BuildOutcomeForRequest(
                    HttpStatusCode.InternalServerError,
                    $"Matched delete resource {id} could not be deleted"),
                StatusCode = HttpStatusCode.InternalServerError,
            };
            return false;
        }

        response = new()
        {
            Resource = resource,
            ResourceType = resourceType,
            Id = id,
            Outcome = SerializationUtils.BuildOutcomeForRequest(HttpStatusCode.OK, $"Deleted {resourceType}/{id}"),
            StatusCode = HttpStatusCode.OK,
        };
        return true;
    }

    /// <summary>
    /// Validates the search parameters in a type-level search request for a given FHIR resource type.
    /// </summary>
    /// <param name="resourceType">
    /// The FHIR resource type to validate the search parameters against.
    /// </param>
    /// <param name="searchString">
    /// The raw search string (query parameters) to validate.
    /// </param>
    /// <returns>
    /// A tuple containing a summary message and a list of results for each search parameter.
    /// Each result includes the search parameter name, value, a boolean indicating if it is valid, and a message.
    /// </returns>
    public (string Message, List<(string SpName, string SpValue, bool IsOk, string Message)> Results) ValidateTypeSearchRequest(
        string resourceType,
        string searchString)
    {
        List<(string spName, string spValue, bool isOk, string message)> results = [];

        if (!_store.TryGetValue(resourceType, out IVersionedResourceStore? rs))
        {
            return ($"Resource type: {resourceType} is not supported", []);
        }

        // parse search parameters
        ParsedSearchParameter[] parameters = ParsedSearchParameter.Parse(
            searchString,
            this,
            rs,
            resourceType);

        HashSet<string> usedLiterals = [];

        int ignoredParameters = 0;
        int processedParameters = 0;

        // iterate over our search parameters
        foreach (ParsedSearchParameter parameter in parameters)
        {
            usedLiterals.Add(parameter.RequestedKeyLiteral ?? parameter.Name);

            if (parameter.IgnoredParameter)
            {
                results.Add((
                    spName: parameter.RequestedKeyLiteral,
                    spValue: parameter.RequestedValueLiteral,
                    false,
                    parameter.IgnoredReason ?? $"Failed to process")!);

                ignoredParameters++;
                continue;
            }

            results.Add((
                spName: parameter.RequestedKeyLiteral,
                spValue: parameter.RequestedValueLiteral,
                true,
                $"Processed successfully")!);
            processedParameters++;
        }

        // parse search result parameters
        ParsedResultParameters resultParameters = new ParsedResultParameters(
            searchString,
            this,
            rs,
            resourceType);

        // foreach ((string key, string value) in resultParameters.RawParameters)
        // {
        //     usedLiterals.Add(key);
        //     results.Add((
        //         spName: key,
        //         spValue: value,
        //         true,
        //         $"Processed successfully")!);
        //     processedParameters++;
        // }

        // check for parameters that failed to parse as query parameters
        System.Collections.Specialized.NameValueCollection query = System.Web.HttpUtility.ParseQueryString(searchString);
        foreach (string key in query)
        {
            if (string.IsNullOrWhiteSpace(key))
            {
                continue;
            }

            if (usedLiterals.Contains(key))
            {
                continue;
            }

            string value = query[key] ?? string.Empty;

            if (resultParameters.RawParameters.Contains((key, value)))
            {
                results.Add((
                    spName: key,
                    spValue: value,
                    true,
                    $"Processed successfully")!);
                processedParameters++;
                continue;
            }

            results.Add((
                spName: key,
                spValue: value,
                false,
                $"'{key}={value}' failed to process.  E.g., unknown search parameter or invalid value")!);

            ignoredParameters++;
        }

        return ($"Valid: {processedParameters}, Invalid: {ignoredParameters}", results);
    }


    /// <summary>Type search.</summary>
    /// <param name="ctx">     The request context.</param>
    /// <param name="response">[out] The response data.</param>
    /// <returns>A HttpStatusCode.</returns>
    public bool TypeSearch(
        FhirRequestContext ctx,
        out FhirResponseContext response)
    {
        bool success = DoTypeSearch(
            ctx,
            out response);

        // Direct requests and form searches may carry _summary only in the search parameters.
        string searchQueryParams = SearchQuery(ctx);
        string summaryFlag = string.IsNullOrEmpty(ctx.SerializeSummaryFlag)
            ? System.Web.HttpUtility.ParseQueryString(searchQueryParams)["_summary"] ?? string.Empty
            : ctx.SerializeSummaryFlag;

        string sr = response.Resource is null ? string.Empty : SerializationUtils.SerializeFhir((Resource)response.Resource, ctx.DestinationFormat, ctx.SerializePretty, summaryFlag);
        string so = response.Outcome is null ? string.Empty : SerializationUtils.SerializeFhir((Resource)response.Outcome, ctx.DestinationFormat, ctx.SerializePretty);

        response = response with
        {
            MimeType = ctx.DestinationFormat,
            SerializedResource = sr,
            SerializedOutcome = so,
        };

        return success;
    }

    internal Action<string, ParsedSearchParameter[]>? NestedTypeSearchObserver { get; set; }

    internal sealed record PageObserver(Action<string> Boundary, Action<int>? RetainedKeyPeak);

    internal System.Runtime.CompilerServices.ConditionalWeakTable<FhirRequestContext, PageObserver> PageObservers { get; } = new();

    private bool ResolveConditionalMatches(FhirRequestContext ctx, string query, string[] types,
        out int count, out string matchedKey, out Resource? match, out FhirResponseContext response)
    {
        count = 0;
        matchedKey = string.Empty;
        match = null;
        if (types.Length == 0)
        {
            response = new()
            {
                Outcome = SerializationUtils.BuildOutcomeForRequest(HttpStatusCode.Forbidden,
                    "System search with no resource types is too costly.", OperationOutcome.IssueType.TooCostly),
                StatusCode = HttpStatusCode.Forbidden,
            };
            return false;
        }
        HashSet<SearchPageSelector.Identity> ids = [];
        DateTimeOffset instant = _clock.GetUtcNow();
        foreach (string type in types.Distinct())
        {
            if (!_store.TryGetValue(type, out IVersionedResourceStore? rs))
            {
                response = new()
                {
                    StatusCode = HttpStatusCode.NotFound,
                    Outcome = SerializationUtils.BuildOutcomeForRequest(HttpStatusCode.NotFound,
                        $"Resource type: {type} is not supported", OperationOutcome.IssueType.NotSupported),
                };
                return false;
            }
            ParsedSearchParameter[] parameters = ParsedSearchParameter.Parse(query, this, rs, type, out List<string> unknown);
            if (TryBuildStrictSearchOutcome(EffectiveSearchHandling(ctx), unknown, parameters, out response))
            {
                return false;
            }
            foreach (SearchPageSelector.Candidate candidate in rs.SearchCandidates(parameters, instant))
            {
                if (CanReturn(ctx, candidate.Body, 's'))
                {
                    ids.Add(candidate.Identity);
                }
            }
        }
        count = ids.Count;
        if (count == 1)
        {
            SearchPageSelector.Identity id = ids.Single();
            matchedKey = id.StoreKey;
            match = _store[id.Type].DetachMatch(id.StoreKey, instant, null);
            if (match is null || !CanReturn(ctx, match, 's'))
            {
                return DenyVisibility(out response);
            }
        }
        response = new();
        return true;
    }

    internal Resource[] DoNestedTypeSearch(string resourceType, ParsedSearchParameter[] parameters)
    {
        NestedTypeSearchObserver?.Invoke(resourceType, parameters);

        if (!_store.TryGetValue(resourceType, out IVersionedResourceStore? ivrs))
        {
            return [];
        }

        return ivrs.TypeSearch(parameters, true)!.ToArray();
    }

    /// <summary>
    /// Resolves the effective <see cref="SearchParameterHandling"/> for a request.
    /// An explicit <c>Prefer: handling=…</c> header wins (the last directive is used
    /// if the header is multi-valued); otherwise the tenant default applies —
    /// <see cref="SearchParameterHandling.Strict"/> when <c>--strict</c>, lenient otherwise.
    /// </summary>
    /// <param name="ctx">The incoming request context.</param>
    /// <returns>Effective handling mode for this request.</returns>
    private SearchParameterHandling EffectiveSearchHandling(FhirRequestContext ctx)
    {
        if (ctx.RequestHeaders.TryGetValue("Prefer", out StringValues prefer))
        {
            // Walk from the last header value to the first; within each value walk
            // directives from last to first. Spec wording is that the last
            // appearance wins.
            for (int v = prefer.Count - 1; v >= 0; v--)
            {
                string? value = prefer[v];
                if (string.IsNullOrEmpty(value))
                {
                    continue;
                }

                string[] directives = value.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
                for (int d = directives.Length - 1; d >= 0; d--)
                {
                    string directive = directives[d];
                    if (!directive.StartsWith("handling=", StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }

                    string handlingValue = directive["handling=".Length..].Trim();
                    if (handlingValue.Equals("strict", StringComparison.OrdinalIgnoreCase))
                    {
                        return SearchParameterHandling.Strict;
                    }

                    if (handlingValue.Equals("lenient", StringComparison.OrdinalIgnoreCase))
                    {
                        return SearchParameterHandling.Lenient;
                    }
                }
            }
        }

        return _config.Strict ? SearchParameterHandling.Strict : SearchParameterHandling.Lenient;
    }

    /// <summary>
    /// Aggregates strict search issues from unknown parameters, fully-ignored
    /// parameters, and per-value malformations, and produces a 400 response when
    /// any are present and the effective handling is strict.
    /// </summary>
    /// <param name="handling">          The effective handling mode for the request.</param>
    /// <param name="unknownParameters"> Query-string keys not recognized for the resource type.</param>
    /// <param name="parameters">        The parsed (and partially-validated) parameters.</param>
    /// <param name="response">          [out] When the method returns true, the 400 response.</param>
    /// <returns>True if the caller should short-circuit with the strict response; false otherwise.</returns>
    private bool TryBuildStrictSearchOutcome(
        SearchParameterHandling handling,
        List<string> unknownParameters,
        ParsedSearchParameter[] parameters,
        out FhirResponseContext response,
        bool invalidOffset = false)
    {
        if (handling != SearchParameterHandling.Strict && !invalidOffset)
        {
            response = new();
            return false;
        }

        List<(StrictRuleCode Rule, string Message, OperationOutcome.IssueType IssueType)> issues = [];

        if (invalidOffset)
        {
            issues.Add((StrictRuleCode.SearchMalformedParameter, "_offset requires one nonnegative integer.",
                OperationOutcome.IssueType.Invalid));
        }

        foreach (string key in unknownParameters.Where(_ => handling == SearchParameterHandling.Strict))
        {
            issues.Add((
                StrictRuleCode.SearchUnknownParameter,
                $"Unknown search parameter '{key}' for this resource type.",
                OperationOutcome.IssueType.NotSupported));
        }

        foreach (ParsedSearchParameter parameter in parameters.Where(_ => handling == SearchParameterHandling.Strict))
        {
            if (parameter.IgnoredParameter)
            {
                issues.Add((
                    StrictRuleCode.SearchMalformedParameter,
                    $"Search parameter '{parameter.Name}' was rejected as malformed (modifier, chain, or value parse failure).",
                    OperationOutcome.IssueType.Invalid));
                continue;
            }

            for (int i = 0; i < parameter.IgnoredValueFlags.Length; i++)
            {
                if (!parameter.IgnoredValueFlags[i])
                {
                    continue;
                }

                string offending = (parameter.Values is not null && i < parameter.Values.Length)
                    ? parameter.Values[i] ?? string.Empty
                    : string.Empty;

                issues.Add((
                    StrictRuleCode.SearchMalformedParameter,
                    $"Search parameter '{parameter.Name}' value '{offending}' was rejected as malformed.",
                    OperationOutcome.IssueType.Invalid));
            }
        }

        if (issues.Count == 0)
        {
            response = new();
            return false;
        }

        response = new()
        {
            Outcome = SerializationUtils.BuildOutcomeForStrictRules(
                HttpStatusCode.BadRequest,
                issues,
                _config.FhirVersion),
            StatusCode = HttpStatusCode.BadRequest,
        };
        return true;
    }

    /// <summary>Executes the type search operation.</summary>
    /// <param name="ctx">The request and related context.</param>
    /// <param name="response">[out] The response status, resource, outcome, and context.</param>
    /// <returns>A HttpStatusCode.</returns>
    internal bool DoTypeSearch(
        FhirRequestContext ctx,
        out FhirResponseContext response)
    {
        string searchQueryParams = SearchQuery(ctx);

        if (string.IsNullOrEmpty(ctx.ResourceType))
        {
            response = new()
            {
                Outcome = SerializationUtils.BuildOutcomeForRequest(
                    HttpStatusCode.BadRequest,
                    "Resource type is required for type search interactions",
                    OperationOutcome.IssueType.Structure),
                StatusCode = HttpStatusCode.BadRequest,
            };
            return false;
        }

        if (!_store.TryGetValue(ctx.ResourceType, out IVersionedResourceStore? rs))
        {
            response = new()
            {
                Outcome = SerializationUtils.BuildOutcomeForRequest(
                    HttpStatusCode.NotFound,
                    $"Resource type: {ctx.ResourceType} is not supported",
                    OperationOutcome.IssueType.NotSupported),
                StatusCode = HttpStatusCode.NotFound,
            };
            return false;
        }

        IFhirInteractionHook[] hooks = GetHooks(ctx.ResourceType, Common.StoreInteractionCodes.TypeSearch);
        foreach (IFhirInteractionHook hook in hooks)
        {
            if (!hook.HookRequestStates.Contains(Common.HookRequestStateCodes.Pre))
            {
                continue;
            }

            _ = hook.DoInteractionHook(
                ctx,
                this,
                rs,
                null,
                out FhirResponseContext hr);

            // check for the hook indicating processing is complete
            if (hr.StatusCode is not null)
            {
                return FinishVisibilityHook(ctx, hr, 's', out response);
            }
        }

        // parse search parameters
        ParsedSearchParameter[] parameters = ParsedSearchParameter.Parse(
            searchQueryParams,
            this,
            rs,
            ctx.ResourceType,
            out List<string> unknownSearchKeys);

        // Strict search handling: reject unknown / malformed parameters with 400
        // when the effective Prefer: handling=strict is in effect (either the
        // tenant is strict, or the client explicitly sent the header).
        ParsedResultParameters resultParameters = new(searchQueryParams, this, rs, ctx.ResourceType);
        if (TryBuildStrictSearchOutcome(
                EffectiveSearchHandling(ctx),
                unknownSearchKeys,
                parameters,
                out FhirResponseContext strictResponse, resultParameters.InvalidOffset))
        {
            response = strictResponse;
            return false;
        }

        DateTimeOffset instant = _clock.GetUtcNow();
        Bundle bundle = BuildSearchPage(ctx, $"/{ctx.ResourceType}", instant, resultParameters,
            [new(ctx.ResourceType, parameters, resultParameters, rs.SearchCandidates(parameters, instant))]);
        return FinishSearch(ctx, hooks, rs, bundle, "Type search successful", out response);
    }

    private sealed record SearchSource(string Type, ParsedSearchParameter[] Parameters,
        ParsedResultParameters Result, IEnumerable<SearchPageSelector.Candidate> Candidates);

    private static string SearchQuery(FhirRequestContext ctx) =>
        !string.IsNullOrEmpty(ctx.SourceContent) && string.Equals(ctx.SourceFormat?.Split(';', 2)[0].Trim(),
            "application/x-www-form-urlencoded", StringComparison.OrdinalIgnoreCase) ? ctx.SourceContent : ctx.UrlQuery;

    private Bundle BuildSearchPage(FhirRequestContext ctx, string path, DateTimeOffset instant,
        ParsedResultParameters controls, List<SearchSource> sources)
    {
        System.Collections.Specialized.NameValueCollection query = System.Web.HttpUtility.ParseQueryString(SearchQuery(ctx));
        Dictionary<string, ParsedResultParameters> byType = sources.ToDictionary(s => s.Type, s => s.Result);
        Dictionary<string, ParsedResultParameters.SortRequest> sortByLiteral = sources.SelectMany(s => s.Result.SortRequests)
            .DistinctBy(s => s.RequestLiteral).ToDictionary(s => s.RequestLiteral);
        string[][] sortOccurrences = (query.GetValues("_sort") ?? []).Select(v =>
            v.Split(',').Where(sortByLiteral.ContainsKey).ToArray()).Where(v => v.Length != 0).ToArray();
        ParsedResultParameters.SortRequest[] sort = sortOccurrences.SelectMany(v => v).Distinct()
            .Select(literal => sortByLiteral[literal]).ToArray();
        PageObservers.TryGetValue(ctx, out PageObserver? observer);
        Action<string>? observe = observer?.Boundary;
        SearchPageSelector page = new(sources.SelectMany(s => s.Candidates).Where(c => CanReturn(ctx, c.Body, 's')),
            controls, this, sort, byType, observer?.RetainedKeyPeak);
        string root = getBaseUrl(ctx);
        // Replay each applied input occurrence once, even when several types parsed it.
        HashSet<(string?, string?)> accepted = sources.SelectMany(s => s.Parameters).Where(p => !p.IgnoredParameter)
            .Select(p => (p.RequestedKeyLiteral, p.RequestedValueLiteral)).ToHashSet();
        List<(string key, string value)> occurrences = [];
        foreach (string? key in query.AllKeys)
        {
            if (key is not null)
            {
                occurrences.AddRange((query.GetValues(key) ?? []).Where(v => accepted.Contains((key, v))).Select(v => (key, v)));
            }
        }
        occurrences.AddRange(controls.RawParameters.Where(p => p.key != "_sort"));
        occurrences.AddRange(sortOccurrences.Select(v => ("_sort", string.Join(',', v))));
        string Link(int? offset)
        {
            IEnumerable<(string key, string value)> applied = occurrences.Where(p => offset is null || p.key != "_offset");
            if (offset is not null)
            {
                applied = applied.Append(("_offset", offset.Value.ToString(System.Globalization.CultureInfo.InvariantCulture)));
            }
            string encoded = string.Join('&', applied.Select(p => $"{Uri.EscapeDataString(p.key)}={Uri.EscapeDataString(p.value)}"));
            return root + path + (encoded.Length == 0 ? string.Empty : "?" + encoded);
        }
        Bundle bundle = new()
        {
            Type = Bundle.BundleType.Searchset,
            Total = page.Total,
            Link = [new() { Relation = "self", Url = Link(null) }],
        };
        observe?.Invoke("selected");
        HashSet<SearchPageSelector.Identity> addedIds = [];
        List<SearchPageSelector.Candidate> primaries = [];
        foreach (SearchPageSelector.Identity id in page.Matches)
        {
            Resource? resource = _store[id.Type].DetachMatch(id.StoreKey, instant, observe is null ? null : () => observe("detached"));
            if (resource is not null && CanReturn(ctx, resource, 's'))
            {
                string relativeUrl = $"{id.Type}/{id.StoreKey}";
                primaries.Add(new(id, resource));
                addedIds.Add(id);
                bundle.AddSearchEntry(resource, $"{root}/{relativeUrl}", Bundle.SearchEntryMode.Match);
            }
        }
        if (page.NextOffset is int next && bundle.Entry.Count != 0)
        {
            bundle.Link.Add(new() { Relation = "next", Url = Link(next) });
        }
        foreach (SearchPageSelector.Candidate primary in primaries)
        {
            ParsedResultParameters result = byType[primary.Identity.Type];
            if (result.Inclusions.ContainsKey(primary.Identity.Type))
            {
                observe?.Invoke("expanded");
                AddVisibleInclusions(ctx, bundle, InclusionCandidates(primary.Body, primary.Body.ToPocoNode(), result, null), root, addedIds);
            }
            if (result.ReverseInclusions.Any())
            {
                observe?.Invoke("expanded");
                AddVisibleInclusions(ctx, bundle, ReverseInclusionSearches(primary.Identity, result)
                    .SelectMany(search => search.Store.SearchCandidates(search.Parameters, instant)), root, addedIds);
            }
        }

        return bundle;
    }

    /// <summary>Compartment search.</summary>
    /// <param name="ctx">     The request context.</param>
    /// <param name="response">[out] The response data.</param>
    /// <returns>A HttpStatusCode.</returns>
    public bool CompartmentSearch(
        FhirRequestContext ctx,
        out FhirResponseContext response)
    {
        bool success = DoCompartmentSearch(
            ctx,
            out response);

        string searchQueryParams = SearchQuery(ctx);
        string summaryFlag = string.IsNullOrEmpty(ctx.SerializeSummaryFlag)
            ? System.Web.HttpUtility.ParseQueryString(searchQueryParams)["_summary"] ?? string.Empty
            : ctx.SerializeSummaryFlag;

        string sr = response.Resource is null
            ? string.Empty
            : SerializationUtils.SerializeFhir((Resource)response.Resource, ctx.DestinationFormat, ctx.SerializePretty, summaryFlag);

        string so = response.Outcome is null
            ? string.Empty
            : SerializationUtils.SerializeFhir((Resource)response.Outcome, ctx.DestinationFormat, ctx.SerializePretty);

        response = response with
        {
            MimeType = ctx.DestinationFormat,
            SerializedResource = sr,
            SerializedOutcome = so,
        };

        return success;
    }

    private bool CanReturn(FhirRequestContext ctx, Resource r, char action)
    {
        if (ctx.Authorization is null)
        {
            return true;
        }

        switch (ctx.Authorization.PermissionFor(r.TypeName, action))
        {
            case AuthorizationInfo.ResourcePermission.Unrestricted:
                return true;
            case AuthorizationInfo.ResourcePermission.None:
                return false;
        }

        string id = ctx.Authorization.LaunchPatient;
        if (!string.IsNullOrEmpty(id) && id.StartsWith("Patient/", StringComparison.Ordinal))
        {
            id = id[8..];
        }
        if (string.IsNullOrEmpty(id) || !Id.IsValidValue(id))
        {
            return false;
        }

        string patient = "Patient/" + id;
        if (r.TypeName == "Patient")
        {
            return patient == "Patient/" + r.Id;
        }

        if (!_compartments.TryGetValue("Patient", out ParsedCompartment? compartment) ||
            !compartment.IncludedResources.TryGetValue(r.TypeName, out ParsedCompartment.IncludedResource? ir))
        {
            return false;
        }

        PocoNode node = r.ToPocoNode();
        foreach (string code in ir.SearchParamCodes)
        {
            ParsedSearchParameter[] predicates = ParsedSearchParameter.Parse(
                $"?{Uri.EscapeDataString(code)}={patient}", this, _store[r.TypeName], r.TypeName);
            if (predicates is [{ IgnoredParameter: false, CompiledExpression: not null,
                ParamType: SearchParamType.Reference, Modifier: SearchModifierCodes.None } predicate] &&
                predicate.Name == code && _searchTester.TestForMatch(node, predicates))
            {
                return true;
            }
        }

        return false;
    }

    private static bool DenyVisibility(out FhirResponseContext response)
    {
        response = new()
        {
            StatusCode = HttpStatusCode.Forbidden,
            Outcome = SerializationUtils.BuildOutcomeForRequest(HttpStatusCode.Forbidden,
                "Resource is not visible to this grant.", OperationOutcome.IssueType.Forbidden),
        };
        return false;
    }

    private static bool RequiresHookCheck(FhirRequestContext ctx) =>
        ctx.Authorization is not null &&
        !(ctx.Authorization.Key == Guid.Empty.ToString() && ctx.Authorization.UserScopes.Contains("*.*"));

    private bool FinishSearch(FhirRequestContext ctx, IFhirInteractionHook[] hooks, IVersionedResourceStore? rs,
        Bundle bundle, string diagnostic, out FhirResponseContext response)
    {
        bool checkBundle = false;
        string? trustedNext = bundle.NextLink?.OriginalString;
        foreach (IFhirInteractionHook hook in hooks)
        {
            if (!hook.HookRequestStates.Contains(Common.HookRequestStateCodes.Post))
            {
                continue;
            }

            _ = hook.DoInteractionHook(ctx, this, rs, bundle, out FhirResponseContext hr);
            if (hr.StatusCode is not null)
            {
                return FinishVisibilityHook(ctx, hr, 's', out response);
            }

            // The hook may change the bundle in place, even without returning a replacement.
            checkBundle = RequiresHookCheck(ctx);
            if (hr.Resource is Bundle replacement)
            {
                bundle = replacement;
                trustedNext = null;
            }
            else if (checkBundle && hr.Resource is not null)
            {
                return DenyVisibility(out response);
            }
            bundle.Link.RemoveAll(link => link.Relation == "next" && (trustedNext is null || link.Url != trustedNext));
        }

        response = new()
        {
            Resource = checkBundle ? CheckedHookBundle(ctx, bundle) : bundle,
            ResourceType = "Bundle",
            Outcome = SerializationUtils.BuildOutcomeForRequest(HttpStatusCode.OK, diagnostic),
            StatusCode = HttpStatusCode.OK,
        };
        return true;
    }

    private bool FinishVisibilityHook(FhirRequestContext ctx, FhirResponseContext hook, char action, out FhirResponseContext response)
    {
        if (!RequiresHookCheck(ctx))
        {
            if (action == 's' && hook.Resource is Bundle searchBundle)
            {
                searchBundle.Link.RemoveAll(link => link.Relation == "next");
            }
            response = action == 's' ? hook with { SerializedResource = string.Empty } : hook;
            return true;
        }

        if ((int?)hook.StatusCode >= 400)
        {
            // Preserve the diagnostic classification, not free text, references, extensions
            // or pre-serialized data that may describe an unchecked resource.
            OperationOutcome diagnostic = SerializationUtils.BuildOutcomeForRequest(
                hook.StatusCode.Value, "Interaction hook declined the request.");
            if (hook.Outcome is OperationOutcome outcome && outcome.Issue.Count > 0)
            {
                diagnostic.Issue = outcome.Issue.Select(issue => new OperationOutcome.IssueComponent
                {
                    Code = issue.Code,
                    Severity = issue.Severity,
                }).ToList();
            }
            response = new()
            {
                StatusCode = hook.StatusCode,
                Outcome = diagnostic,
            };
            return false;
        }

        Resource? checkedResource = action == 's'
            ? hook.Resource is Bundle bundle ? CheckedHookBundle(ctx, bundle) : null
            : hook.Resource is Resource resource && CanReturn(ctx, resource, action) ? resource : null;
        if (checkedResource is null)
        {
            return DenyVisibility(out response);
        }

        response = new()
        {
            Resource = checkedResource,
            ResourceType = checkedResource.TypeName,
            Id = checkedResource.Id ?? string.Empty,
            ETag = action == 'r' && !string.IsNullOrEmpty(checkedResource.Meta?.VersionId)
                ? $"W/\"{checkedResource.Meta.VersionId}\"" : string.Empty,
            LastModified = action == 'r' ? checkedResource.Meta?.LastUpdated?.UtcDateTime.ToString("r") ?? string.Empty : string.Empty,
            Location = action == 'r' && !string.IsNullOrEmpty(checkedResource.Id)
                ? $"{getBaseUrl(ctx)}/{checkedResource.TypeName}/{checkedResource.Id}" : string.Empty,
            Outcome = SerializationUtils.BuildOutcomeForRequest(hook.StatusCode!.Value, "Interaction hook completed the request."),
            StatusCode = hook.StatusCode,
        };
        return true;
    }

    // Never copy hook-provided totals, links, entry metadata, or serialized bodies.
    private Bundle CheckedHookBundle(FhirRequestContext ctx, Bundle source)
    {
        Bundle result = new() { Type = Bundle.BundleType.Searchset, Total = 0 };
        System.Collections.Specialized.NameValueCollection query = System.Web.HttpUtility.ParseQueryString(SearchQuery(ctx));
        bool countOnly = ctx.SerializeSummaryFlag == "count" || query["_summary"] == "count" ||
            (int.TryParse(query["_count"], out int count) && count == 0);
        foreach (Bundle.EntryComponent entry in source.Entry)
        {
            if (entry.Resource is not Resource resource || !CanReturn(ctx, resource, 's'))
            {
                continue;
            }

            Bundle.SearchEntryMode mode = entry.Search?.Mode ?? Bundle.SearchEntryMode.Match;
            if (mode == Bundle.SearchEntryMode.Match)
            {
                result.Total++;
            }

            if (!countOnly)
            {
                result.AddSearchEntry(resource, $"{getBaseUrl(ctx)}/{resource.TypeName}/{resource.Id}", mode);
            }
        }
        return result;
    }


    /// <summary>Executes the compartment search operation.</summary>
    /// <param name="ctx">The request and related context.</param>
    /// <param name="response">[out] The response status, resource, outcome, and context.</param>
    /// <returns>A HttpStatusCode.</returns>
    internal bool DoCompartmentSearch(
        FhirRequestContext ctx,
        out FhirResponseContext response)
    {
        string searchQueryParams = SearchQuery(ctx);

        // check to see if we have a compartment type
        if (string.IsNullOrEmpty(ctx.CompartmentType))
        {
            response = new()
            {
                Outcome = SerializationUtils.BuildOutcomeForRequest(
                    HttpStatusCode.BadRequest,
                    "Compartment type is required for compartment search interactions",
                    OperationOutcome.IssueType.Structure),
                StatusCode = HttpStatusCode.BadRequest,
            };
            return false;
        }

        // check to see if the compartment resource is supported
        if (!_store.TryGetValue(ctx.CompartmentType, out IVersionedResourceStore? compartmentRS))
        {
            response = new()
            {
                Outcome = SerializationUtils.BuildOutcomeForRequest(
                    HttpStatusCode.NotFound,
                    $"Compartment Resource type: {ctx.CompartmentType} is not supported",
                    OperationOutcome.IssueType.NotSupported),
                StatusCode = HttpStatusCode.NotFound,
            };
            return false;
        }

        // check to see if we have a compatible compartment definition
        if (!_compartments.TryGetValue(ctx.CompartmentType, out ParsedCompartment? compartment))
        {
            response = new()
            {
                Outcome = SerializationUtils.BuildOutcomeForRequest(
                    HttpStatusCode.NotFound,
                    $"Compartment type: {ctx.CompartmentType} is not supported",
                    OperationOutcome.IssueType.NotSupported),
                StatusCode = HttpStatusCode.NotFound,
            };
            return false;
        }

        IFhirInteractionHook[] hooks = GetHooks(ctx.CompartmentType, Common.StoreInteractionCodes.CompartmentSearch);
        foreach (IFhirInteractionHook hook in hooks)
        {
            if (!hook.HookRequestStates.Contains(Common.HookRequestStateCodes.Pre))
            {
                continue;
            }

            _ = hook.DoInteractionHook(
                ctx,
                this,
                compartmentRS,
                null,
                out FhirResponseContext hr);

            // check for the hook indicating processing is complete
            if (hr.StatusCode is not null)
            {
                return FinishVisibilityHook(ctx, hr, 's', out response);
            }
        }

        List<SearchSource> sources = [];
        DateTimeOffset instant = _clock.GetUtcNow();
        ParsedResultParameters controls = new(searchQueryParams, this, compartmentRS, ctx.CompartmentType);
        if (controls.InvalidOffset && TryBuildStrictSearchOutcome(EffectiveSearchHandling(ctx), [], [], out response, true))
        {
            return false;
        }
        SearchParameterHandling effectiveHandling = EffectiveSearchHandling(ctx);

        // iterate across the compartment resources
        foreach ((string resourceType, ParsedCompartment.IncludedResource ir) in compartment.IncludedResources.OrderBy(kv => kv.Key, StringComparer.Ordinal))
        {
            // check to see if we support this resource type
            if (!_store.TryGetValue(resourceType, out IVersionedResourceStore? rs))
            {
                // skip
                continue;
            }

            // parse the search parameters in the context of this resource
            ParsedSearchParameter[] parameters = ParsedSearchParameter.Parse(
                searchQueryParams,
                this,
                rs,
                resourceType,
                out List<string> unknownSearchKeys);

            // Strict search handling — same contract as DoTypeSearch. The
            // compartment-filter parameters built below are internal (synthesized
            // from the compartment definition) and stay on the legacy overload.
            if (TryBuildStrictSearchOutcome(
                    effectiveHandling,
                    unknownSearchKeys,
                    parameters,
                    out FhirResponseContext strictResponse))
            {
                response = strictResponse;
                return false;
            }

            ParsedResultParameters result = new(searchQueryParams, this, rs, resourceType);
            sources.Add(new(resourceType, parameters, result, CompartmentCandidates(ctx, resourceType, rs, ir, parameters, instant)));
        }

        Bundle bundle = BuildSearchPage(ctx, $"/{ctx.CompartmentType}/{ctx.Id}/*", instant, controls, sources);
        return FinishSearch(ctx, hooks, compartmentRS, bundle, "Compartment search successful", out response);
    }

    private IEnumerable<SearchPageSelector.Candidate> CompartmentCandidates(FhirRequestContext ctx, string type, IVersionedResourceStore rs,
        ParsedCompartment.IncludedResource member, ParsedSearchParameter[] parameters, DateTimeOffset instant)
    {
        ParsedSearchParameter[] filters = member.SearchParamCodes.SelectMany(code =>
            ParsedSearchParameter.Parse($"?{code}={ctx.CompartmentType}/{ctx.Id}", this, rs, type))
            .Where(p => !p.IgnoredParameter && p.CompiledExpression is not null).ToArray();
        return filters.Length switch
        {
            0 => [],
            1 => rs.SearchCandidates([.. parameters, filters[0]], instant),
            _ => rs.SearchCandidates(parameters, instant)
                .Where(c => filters.Any(f => _searchTester.TestForMatch(c.Body.ToPocoNode(), [f]))),
        };
    }

    /// <summary>Compartment search, restricted to a single type.</summary>
    /// <param name="ctx">     The request context.</param>
    /// <param name="response">[out] The response data.</param>
    /// <returns>A HttpStatusCode.</returns>
    public bool CompartmentTypeSearch(
        FhirRequestContext ctx,
        out FhirResponseContext response)
    {
        bool success = DoCompartmentTypeSearch(
            ctx,
            out response);

        string searchQueryParams = SearchQuery(ctx);
        string summaryFlag = string.IsNullOrEmpty(ctx.SerializeSummaryFlag)
            ? System.Web.HttpUtility.ParseQueryString(searchQueryParams)["_summary"] ?? string.Empty
            : ctx.SerializeSummaryFlag;

        string sr = response.Resource is null
            ? string.Empty
            : SerializationUtils.SerializeFhir((Resource)response.Resource, ctx.DestinationFormat, ctx.SerializePretty, summaryFlag);

        string so = response.Outcome is null
            ? string.Empty
            : SerializationUtils.SerializeFhir((Resource)response.Outcome, ctx.DestinationFormat, ctx.SerializePretty);

        response = response with
        {
            MimeType = ctx.DestinationFormat,
            SerializedResource = sr,
            SerializedOutcome = so,
        };

        return success;
    }

    /// <summary>Executes the compartment type search operation.</summary>
    /// <param name="ctx">The request and related context.</param>
    /// <param name="response">[out] The response status, resource, outcome, and context.</param>
    /// <returns>A HttpStatusCode.</returns>
    internal bool DoCompartmentTypeSearch(
        FhirRequestContext ctx,
        out FhirResponseContext response)
    {
        string searchQueryParams = SearchQuery(ctx);

        // check to see if we have a compartment type
        if (string.IsNullOrEmpty(ctx.CompartmentType))
        {
            response = new()
            {
                Outcome = SerializationUtils.BuildOutcomeForRequest(
                    HttpStatusCode.BadRequest,
                    "Compartment type is required for compartment type search interactions",
                    OperationOutcome.IssueType.Structure),
                StatusCode = HttpStatusCode.BadRequest,
            };
            return false;
        }

        // check to see if the compartment resource is supported
        if (!_store.TryGetValue(ctx.CompartmentType, out IVersionedResourceStore? compartmentRS))
        {
            response = new()
            {
                Outcome = SerializationUtils.BuildOutcomeForRequest(
                    HttpStatusCode.NotFound,
                    $"Compartment Resource type: {ctx.CompartmentType} is not supported",
                    OperationOutcome.IssueType.NotSupported),
                StatusCode = HttpStatusCode.NotFound,
            };
            return false;
        }

        // check to see if we have a compatible compartment definition
        if (!_compartments.TryGetValue(ctx.CompartmentType, out ParsedCompartment? compartment))
        {
            response = new()
            {
                Outcome = SerializationUtils.BuildOutcomeForRequest(
                    HttpStatusCode.NotFound,
                    $"Compartment type: {ctx.CompartmentType} is not supported",
                    OperationOutcome.IssueType.NotSupported),
                StatusCode = HttpStatusCode.NotFound,
            };
            return false;
        }

        // check to see if we have a resource type
        if (string.IsNullOrEmpty(ctx.ResourceType))
        {
            response = new()
            {
                Outcome = SerializationUtils.BuildOutcomeForRequest(
                    HttpStatusCode.BadRequest,
                    "Resource type is required for compartment type search interactions",
                    OperationOutcome.IssueType.Structure),
                StatusCode = HttpStatusCode.BadRequest,
            };
            return false;
        }

        // get the resource store for the target search resource type
        if (!_store.TryGetValue(ctx.ResourceType, out IVersionedResourceStore? rs))
        {
            response = new()
            {
                Outcome = SerializationUtils.BuildOutcomeForRequest(
                    HttpStatusCode.NotFound,
                    $"Resource type: {ctx.ResourceType} is not supported",
                    OperationOutcome.IssueType.NotSupported),
                StatusCode = HttpStatusCode.NotFound,
            };
            return false;
        }

        // check to see if this resource is defined in this compartment
        if (!compartment.IncludedResources.TryGetValue(ctx.ResourceType, out ParsedCompartment.IncludedResource? compartmentIR))
        {
            response = new()
            {
                Outcome = SerializationUtils.BuildOutcomeForRequest(
                    HttpStatusCode.NotFound,
                    $"Resource type: {ctx.ResourceType} is not supported in compartment {ctx.CompartmentType}",
                    OperationOutcome.IssueType.NotSupported),
                StatusCode = HttpStatusCode.NotFound,
            };
            return false;
        }

        // check for hooks to call before evaluating
        IFhirInteractionHook[] hooks = GetHooks(ctx.ResourceType, Common.StoreInteractionCodes.CompartmentTypeSearch);
        foreach (IFhirInteractionHook hook in hooks)
        {
            if (!hook.HookRequestStates.Contains(Common.HookRequestStateCodes.Pre))
            {
                continue;
            }

            _ = hook.DoInteractionHook(
                ctx,
                this,
                rs,
                null,
                out FhirResponseContext hr);

            // check for the hook indicating processing is complete
            if (hr.StatusCode is not null)
            {
                return FinishVisibilityHook(ctx, hr, 's', out response);
            }
        }

        // parse search parameters
        ParsedSearchParameter[] parameters = ParsedSearchParameter.Parse(
            searchQueryParams,
            this,
            rs,
            ctx.ResourceType, out List<string> unknownSearchKeys);
        ParsedResultParameters result = new(searchQueryParams, this, rs, ctx.ResourceType);
        if (TryBuildStrictSearchOutcome(EffectiveSearchHandling(ctx), unknownSearchKeys, parameters, out response, result.InvalidOffset))
        {
            return false;
        }

        DateTimeOffset instant = _clock.GetUtcNow();
        Bundle bundle = BuildSearchPage(ctx, $"/{ctx.CompartmentType}/{ctx.Id}/{ctx.ResourceType}", instant, result,
            [new(ctx.ResourceType, parameters, result, CompartmentCandidates(ctx, ctx.ResourceType, rs, compartmentIR, parameters, instant))]);
        return FinishSearch(ctx, hooks, rs, bundle, "Compartment type search successful", out response);
    }



    /// <summary>System search.</summary>
    /// <param name="ctx">     The request context.</param>
    /// <param name="response">[out] The response data.</param>
    /// <returns>True if it succeeds, false if it fails.</returns>
    public bool SystemSearch(
        FhirRequestContext ctx,
        out FhirResponseContext response)
    {
        bool success = DoSystemSearch(
            ctx,
            out response);

        string searchQueryParams = SearchQuery(ctx);
        string summaryFlag = string.IsNullOrEmpty(ctx.SerializeSummaryFlag)
            ? System.Web.HttpUtility.ParseQueryString(searchQueryParams)["_summary"] ?? string.Empty
            : ctx.SerializeSummaryFlag;

        string sr = response.Resource is null ? string.Empty : SerializationUtils.SerializeFhir((Resource)response.Resource, ctx.DestinationFormat, ctx.SerializePretty, summaryFlag);
        string so = response.Outcome is null ? string.Empty : SerializationUtils.SerializeFhir((Resource)response.Outcome, ctx.DestinationFormat, ctx.SerializePretty);

        response = response with
        {
            MimeType = ctx.DestinationFormat,
            SerializedResource = sr,
            SerializedOutcome = so,
        };

        return success;
    }

    /// <summary>Executes the system search operation.</summary>
    /// <param name="ctx">     The request context.</param>
    /// <param name="response">[out] The response data.</param>
    /// <returns>True if it succeeds, false if it fails.</returns>
    internal bool DoSystemSearch(
        FhirRequestContext ctx,
        out FhirResponseContext response)
    {
        string searchQueryParams = SearchQuery(ctx);

        // check for _type parameter
        System.Collections.Specialized.NameValueCollection query = System.Web.HttpUtility.ParseQueryString(searchQueryParams);
        string[] resourceTypes = (query["_type"] ?? string.Empty).Split(',', StringSplitOptions.RemoveEmptyEntries);

        if (!resourceTypes.Any())
        {
            response = new()
            {
                Outcome = SerializationUtils.BuildOutcomeForRequest(
                    HttpStatusCode.Forbidden,
                    $"System search with no resource types is too costly.",
                    OperationOutcome.IssueType.TooCostly),
                StatusCode = HttpStatusCode.Forbidden,
            };
            return false;
        }

        IFhirInteractionHook[] hooks = GetHooks(ctx.ResourceType, Common.StoreInteractionCodes.SystemSearch);
        foreach (IFhirInteractionHook hook in hooks)
        {
            if (!hook.HookRequestStates.Contains(Common.HookRequestStateCodes.Pre))
            {
                continue;
            }

            _ = hook.DoInteractionHook(
                ctx,
                this,
                null,
                null,
                out FhirResponseContext hr);

            // check for the hook indicating processing is complete
            if (hr.StatusCode is not null)
            {
                return FinishVisibilityHook(ctx, hr, 's', out response);
            }
        }

        List<SearchSource> sources = [];
        DateTimeOffset instant = _clock.GetUtcNow();
        SearchParameterHandling effectiveHandling = EffectiveSearchHandling(ctx);

        foreach (string resourceType in resourceTypes.Distinct(StringComparer.Ordinal))
        {
            if (!_store.TryGetValue(resourceType, out IVersionedResourceStore? rs))
            {
                response = new()
                {
                    Outcome = SerializationUtils.BuildOutcomeForRequest(HttpStatusCode.BadRequest,
                        $"Resource type: {resourceType} is not supported", OperationOutcome.IssueType.NotSupported),
                    StatusCode = HttpStatusCode.BadRequest,
                };
                return false;
            }
            // parse search parameters
            ParsedSearchParameter[] parameters = ParsedSearchParameter.Parse(
                searchQueryParams,
                this,
                rs,
                resourceType,
                out List<string> unknownSearchKeys);

            // Strict search handling per resource type — _type=A,B,C must
            // produce parameters that all parse against every requested type.
            ParsedResultParameters result = new(searchQueryParams, this, rs, resourceType);
            if (TryBuildStrictSearchOutcome(
                    effectiveHandling,
                    unknownSearchKeys,
                    parameters,
                    out FhirResponseContext strictResponse, result.InvalidOffset))
            {
                response = strictResponse;
                return false;
            }

            sources.Add(new(resourceType, parameters, result, rs.SearchCandidates(parameters, instant)));
        }

        Bundle bundle = BuildSearchPage(ctx, string.Empty, instant, sources[0].Result, sources);
        return FinishSearch(ctx, hooks, null, bundle, "System search successful", out response);
    }

    private void AddVisibleInclusions(FhirRequestContext ctx, Bundle bundle, IEnumerable<SearchPageSelector.Candidate> inclusions,
        string rootUrl, HashSet<SearchPageSelector.Identity> addedIds)
    {
        foreach (SearchPageSelector.Candidate inclusion in inclusions)
        {
            SearchPageSelector.Identity id = inclusion.Identity;
            if (addedIds.Contains(id))
            {
                continue;
            }
            Resource detached = (Resource)inclusion.Body.DeepCopy();
            if (CanReturn(ctx, detached, 's'))
            {
                addedIds.Add(id);
                bundle.AddSearchEntry(detached, $"{rootUrl}/{id.Type}/{id.StoreKey}", Bundle.SearchEntryMode.Include);
            }
        }
    }

    private void AddIterativeInclusions()
    {
        // TODO(ginoc): Add iterative inclusions!
    }

    /// <summary>Enumerates resolve reverse inclusions in this collection.</summary>
    /// <param name="focus">           The focus.</param>
    /// <param name="resultParameters">Options for controlling the result.</param>
    /// <param name="addedIds">        List of identifiers for the added.</param>
    /// <returns>
    /// An enumerator that allows foreach to be used to process resolve reverse inclusions in this
    /// collection.
    /// </returns>
    internal IEnumerable<Resource> ResolveReverseInclusions(
        Resource focus,
        ParsedResultParameters resultParameters,
        HashSet<string> addedIds) =>
        ReverseInclusionSearches(new(focus.TypeName, focus.Id ?? string.Empty), resultParameters)
            .SelectMany(search => search.Store.TypeSearch(search.Parameters))
            .Where(r => addedIds.Add($"{r.TypeName}/{r.Id}")).ToArray();

    private IEnumerable<(IVersionedResourceStore Store, ParsedSearchParameter[] Parameters)> ReverseInclusionSearches(
        SearchPageSelector.Identity focus, ParsedResultParameters resultParameters)
    {
        string matchId = $"{focus.Type}/{focus.StoreKey}";

        foreach ((string reverseResourceType, List<SearchParamDefinition> sps) in resultParameters.ReverseInclusions)
        {
            if (!_store.TryGetValue(reverseResourceType, out IVersionedResourceStore? store))
            {
                continue;
            }

            foreach (SearchParamDefinition sp in sps)
            {
                yield return (store, [new ParsedSearchParameter(this, store, reverseResourceType,
                    sp.Name!, string.Empty, SearchModifierCodes.None, matchId, sp)]);
            }
        }
    }

    /// <summary>Enumerates resolve inclusions in this collection.</summary>
    /// <param name="focus">           The focus.</param>
    /// <param name="focusPN">         The focus pn.</param>
    /// <param name="resultParameters">Options for controlling the result.</param>
    /// <param name="addedIds">        List of identifiers for the added.</param>
    /// <param name="fpContext">       The context.</param>
    /// <returns>
    /// An enumerator that allows foreach to be used to process resolve inclusions in this collection.
    /// </returns>
    internal IEnumerable<Resource> ResolveInclusions(
        Resource focus,
        PocoNode focusPN,
        ParsedResultParameters resultParameters,
        HashSet<string> addedIds,
        FhirEvaluationContext? fpContext) =>
        InclusionCandidates(focus, focusPN, resultParameters, fpContext).Select(c => c.Body)
            .Where(r => addedIds.Add($"{r.TypeName}/{r.Id}")).ToArray();

    private IEnumerable<SearchPageSelector.Candidate> InclusionCandidates(Resource focus, PocoNode focusPN,
        ParsedResultParameters resultParameters, FhirEvaluationContext? fpContext)
    {
        // check for include directives
        if (!resultParameters.Inclusions.ContainsKey(focus.TypeName))
        {
            yield break;
        }

        if (fpContext is null)
        {
            fpContext = new FhirEvaluationContext()
            {
                Resource = focusPN,
                TerminologyService = _terminology,
                ElementResolver = Resolve,
            };
        }

        foreach (SearchParamDefinition sp in resultParameters.Inclusions[focus.TypeName])
        {
            if (string.IsNullOrEmpty(sp.Expression))
            {
                continue;
            }

            IEnumerable<PocoNode> extracted = GetCompiledSearchParameter(
                focus.TypeName,
                sp.Name ?? string.Empty,
                sp.Expression)
                .Invoke(focusPN, fpContext);

            foreach (PocoNode element in extracted)
            {
                if ((element.Poco is not ResourceReference reference))
                {
                    // skip non references
                    Console.WriteLine($"AddInclusions <<< cannot include based on element of type {element.GetType().Name}");
                    continue;
                }

                if ((!string.IsNullOrEmpty(reference.Reference)) &&
                    ResolveLiteralCandidate(reference.Reference) is SearchPageSelector.Candidate literal)
                {
                    if (sp.Target?.Any() ?? false)
                    {
                        // verify this is a valid target type
                        Hl7.Fhir.Model.ResourceType? rt = ModelInfo.FhirTypeNameToResourceType(literal.Identity.Type);

                        if (rt is null ||
                            !sp.Target.Any(t => EnumUtility.GetLiteral(t) == literal.Identity.Type))
                        {
                            continue;
                        }
                    }

                    yield return literal;
                    continue;
                }

                if (reference.Identifier is not null)
                {
                    // check if a type was specified
                    if (!string.IsNullOrEmpty(reference.Type) && _store.TryGetValue(reference.Type, out IVersionedResourceStore? typed) &&
                        typed.ResolveIdentifierCandidate(reference.Identifier.System, reference.Identifier.Value) is SearchPageSelector.Candidate match)
                    {
                        yield return match;
                        continue;
                    }

                    // look through all resources
                    foreach (IVersionedResourceStore store in _store.Values)
                    {
                        if (store.ResolveIdentifierCandidate(reference.Identifier.System, reference.Identifier.Value) is SearchPageSelector.Candidate candidate)
                        {
                            yield return candidate;
                        }
                    }
                }
            }
        }
    }

    /// <summary>Gets the server capabilities.</summary>
    /// <param name="ctx">     The authorization information, if available.</param>
    /// <param name="response">[out] The response data.</param>
    /// <returns>True if it succeeds, false if it fails.</returns>
    public bool GetMetadata(
        FhirRequestContext ctx,
        out FhirResponseContext response)
    {
        bool success = DoGetMetadata(ctx, out response);

        string sr = response.Resource is null ? string.Empty : SerializationUtils.SerializeFhir((Resource)response.Resource, ctx.DestinationFormat, ctx.SerializePretty);
        string so = response.Outcome is null ? string.Empty : SerializationUtils.SerializeFhir((Resource)response.Outcome, ctx.DestinationFormat, ctx.SerializePretty);

        response = response with
        {
            MimeType = ctx.DestinationFormat,
            SerializedResource = sr,
            SerializedOutcome = so,
        };

        return success;
    }

    /// <summary>Executes the get metadata operation.</summary>
    /// <param name="ctx">     The request context.</param>
    /// <param name="response">[out] The response data.</param>
    /// <returns>True if it succeeds, false if it fails.</returns>
    internal bool DoGetMetadata(
        FhirRequestContext ctx,
        out FhirResponseContext response)
    {
        if (!_store.TryGetValue("CapabilityStatement", out IVersionedResourceStore? rs))
        {
            response = new()
            {
                Outcome = SerializationUtils.BuildOutcomeForRequest(
                    HttpStatusCode.InternalServerError,
                    "CapabilityStatement store not available",
                    OperationOutcome.IssueType.Exception),
                StatusCode = HttpStatusCode.InternalServerError,
            };
            return false;
        }

        IFhirInteractionHook[] hooks = GetHooks(ctx.ResourceType, Common.StoreInteractionCodes.SystemCapabilities);
        foreach (IFhirInteractionHook hook in hooks)
        {
            if (!hook.HookRequestStates.Contains(Common.HookRequestStateCodes.Pre))
            {
                continue;
            }

            _ = hook.DoInteractionHook(
                ctx,
                this,
                rs,
                null,
                out FhirResponseContext hr);

            // check for the hook indicating processing is complete
            if (hr.StatusCode is not null)
            {
                response = hr;
                return true;
            }
        }

        Hl7.Fhir.Model.Resource? r = GetCapabilities(ctx);

        if (hooks.Length > 0)
        {
            Resource? sForHook = (Resource?)r?.DeepCopy();

            foreach (IFhirInteractionHook hook in hooks)
            {
                if (hook.HookRequestStates.Contains(Common.HookRequestStateCodes.Post))
                {
                    _ = hook.DoInteractionHook(
                            ctx,
                            this,
                            rs,
                            sForHook,
                            out FhirResponseContext hr);

                    // check for the hook indicating processing is complete
                    if (hr.StatusCode is not null)
                    {
                        response = hr;
                        return true;
                    }

                    // if the hook modified the resource, use that moving forward
                    if (hr.Resource is not null)
                    {
                        sForHook = (Resource)hr.Resource;
                        r = sForHook;
                    }
                }
            }
        }

        if (r is null)
        {
            response = new()
            {
                Outcome = SerializationUtils.BuildOutcomeForRequest(
                    HttpStatusCode.InternalServerError,
                    $"CapabilityStatement could not be retrieved",
                    OperationOutcome.IssueType.Exception),
                StatusCode = HttpStatusCode.InternalServerError,
            };

            return false;
        }

        response = new()
        {
            Resource = r,
            ResourceType = "CapabilityStatement",
            Id = _capabilityStatementId,
            Outcome = SerializationUtils.BuildOutcomeForRequest(
                HttpStatusCode.OK,
                $"Retrieved current CapabilityStatement",
                OperationOutcome.IssueType.Success),
            ETag = string.IsNullOrEmpty(r.Meta?.VersionId) ? string.Empty : $"W/\"{r.Meta.VersionId}\"",
            LastModified = r.Meta?.LastUpdated is null ? string.Empty : r.Meta.LastUpdated.Value.UtcDateTime.ToString("r"),
            Location = string.IsNullOrEmpty(r.Id) ? string.Empty : $"{getBaseUrl(ctx)}/{r.TypeName}/{r.Id}",
            StatusCode = HttpStatusCode.OK,
        };

        return true;
    }

    public record class FeatureQueryResponse
    {
        /// <summary>
        /// name: name of the feature (uri)
        /// </summary>
        public required string Name { get; init; }

        /// <summary>
        /// name: present if provided, used to match responses to requests (uri)
        /// </summary>
        public required string? Context { get; init; }

        /// <summary>
        /// processing-status: code from the server about processing the request (e.g., all-ok, not-supported, etc.)
        /// </summary>
        public required string ProcessingStatus { get; init; }

        /// <summary>
        ///  value:
        ///     if provided in input: the value requested (datatype as defined by the feature) (even if processing fails) (if read from HTTP Query Parameter, default to fhir string type)
        ///     if not provided: the value of the feature (can have multiple repetitions) (uses datatype of feature)
        /// </summary>
        public required List<DataType> Value { get; init; }

        /// <summary>
        /// matches:
        ///     only present if processing was successful (all-ok)
        ///     if a value is provided, does the supplied value match the server feature-supported value
        ///     if a value is not provided, NOT PRESENT
        /// </summary>
        public required bool? Matches { get; init; }
    }

    public bool TryQueryCapabilityFeature(
        string featureName,
        string context,
        DataType? inputValue,
        string? inputRawValue,
        out FeatureQueryResponse response)
    {
        CapabilityStatement cs = GetCapabilities(null);

        switch (featureName)
        {
            case "instantiates":
                return TryTestCapabilityFeatureInstantiates(cs, featureName, context, inputValue, inputRawValue, out response);

            case "read":
                return TryTestCapabilityFeatureInteraction(cs, featureName, context, inputValue, inputRawValue, CapabilityStatement.TypeRestfulInteraction.Read, out response);

            case "create":
                return TryTestCapabilityFeatureInteraction(cs, featureName, context, inputValue, inputRawValue, CapabilityStatement.TypeRestfulInteraction.Create, out response);

            case "update":
                return TryTestCapabilityFeatureInteraction(cs, featureName, context, inputValue, inputRawValue, CapabilityStatement.TypeRestfulInteraction.Update, out response);

            default:
                response = new()
                {
                    Name = featureName,
                    Context = string.IsNullOrEmpty(context) ? null : context,
                    Value = inputValue is not null ? [ inputValue ] : !string.IsNullOrEmpty(inputRawValue) ? [new FhirString(inputRawValue)] : [],
                    Matches = null,
                    ProcessingStatus = "unknown",
                };
                return true;
        }
    }

    private bool TryTestCapabilityFeatureInteraction(
        CapabilityStatement cs,
        string featureName,
        string context,
        DataType? inputValue,
        string? inputRawValue,
        CapabilityStatement.TypeRestfulInteraction interaction,
        out FeatureQueryResponse response)
    {
        // check for no or 'all' context and no value
        if ((string.IsNullOrEmpty(context) || (context == "*")) &&
            (inputValue is null) &&
            string.IsNullOrEmpty(inputRawValue))
        {
            // List<DataType> rValues = cs.Rest
            //     .SelectMany(r => r.Resource)
            //     .Where(r => r.Interaction.Any(i => i.Code == interaction))
            //     .Select(r => (DataType)new Code(r.Type))
            //     .ToList();

            response = new()
            {
                Name = featureName,
                Context = context,
                Value = [ new FhirBoolean(true), new FhirBoolean(false)],
                // Value = rValues,
                Matches = null, // cs.Rest.Any(rest => rest.Resource.Any(r => r.Interaction.Any(i => i.Code == interaction))),
                ProcessingStatus = "all-ok",
            };
            return true;
        }

        // check for specific context and no value
        if ((inputValue is null) &&
            string.IsNullOrEmpty(inputRawValue))
        {
            // return allowed values
            response = new()
            {
                Name = featureName,
                Context = context,
                Value = [ new FhirBoolean(true), new FhirBoolean(false)],
                Matches = null, // cs.Rest.Any(rest => rest.Resource.Any(r => (r.Type == context) && r.Interaction.Any(i => i.Code == interaction))),
                ProcessingStatus = "all-ok",
            };
            return true;
        }

        // check for valid values
        bool? testValue = inputValue switch
        {
            FhirBoolean fb => fb.Value,
            FhirString fs => bool.TryParse(fs.Value, out bool b) ? b : null,
            _ => null,
        };

        testValue ??= string.IsNullOrEmpty(inputRawValue)
            ? null
            : bool.TryParse(inputRawValue, out bool bv)
                ? bv
                : null;

        // check for invalid values
        if (testValue is null)
        {
            response = new()
            {
                Name = featureName,
                Context = context,
                Value = inputValue is not null ? [ inputValue] : !string.IsNullOrEmpty(inputRawValue) ? [new FhirString(inputRawValue)] : [],
                Matches = null,
                ProcessingStatus = "invalid-value",
            };
            return true;
        }

        // check for no or 'all' context and value (tested above)
        if (string.IsNullOrEmpty(context) || (context == "*"))
        {
            response = new()
            {
                Name = featureName,
                Context = context,
                Value = [ new FhirBoolean(testValue) ],
                Matches = cs.Rest.Any(rest => rest.Resource.Any(r => r.Interaction.Any(i => i.Code == interaction) == testValue)),
                ProcessingStatus = "all-ok",
            };
            return true;
        }

        // have context and value
        response = new()
        {
            Name = featureName,
            Context = context,
            Value = [ new FhirBoolean(testValue) ],
            Matches = cs.Rest.Any(rest => rest.Resource.Any(r => (r.Type == context) && (r.Interaction.Any(i => i.Code == interaction) == testValue))),
            ProcessingStatus = "all-ok",
        };
        return true;
    }

    private bool TryTestCapabilityFeatureInstantiates(
        CapabilityStatement cs,
        string featureName,
        string context,
        DataType? inputValue,
        string? inputRawValue,
        out FeatureQueryResponse response)
    {
        // check for specific value request
        string testValue = !string.IsNullOrEmpty(inputRawValue)
            ? inputRawValue
            : inputValue?.ToString() ?? string.Empty;
        bool? testBool = bool.TryParse(testValue, out bool b) ? b : null;

        // check for context and fail it if present
        if (!string.IsNullOrEmpty(context))
        {
            response = new()
            {
                Name = featureName,
                Context = context,
                Value =  testBool is not null ? [ new FhirBoolean(testBool) ] : [],
                Matches = null,
                ProcessingStatus = "invalid-context",
            };
            return true;
        }

        // check for enumeration request
        if (string.IsNullOrEmpty(inputRawValue) && (inputValue is null))
        {
            List<DataType> rValues = cs.Instantiates.Select(i => (DataType)new Canonical(i)).ToList();

            if (rValues.Count == 0)
            {
                rValues = inputValue is not null ? [inputValue] : !string.IsNullOrEmpty(inputRawValue) ? [new FhirString(inputRawValue)] : [];
            }

            response = new()
            {
                Name = featureName,
                Context = null,
                Value = rValues,
                Matches = null,
                ProcessingStatus = "all-ok",
            };

            return true;
        }

        Canonical testCanonical = new Canonical(testValue);

        List<DataType> responseValues = cs.Instantiates
            .Where(i => i?.Equals(testValue, StringComparison.Ordinal) ?? false)
            .Select(i => (DataType)new Canonical(i))
            .ToList();

        response = new()
        {
            Name = featureName,
            Context = null,
            Value = responseValues.Count != 0 ? responseValues : [testCanonical],
            Matches = responseValues.Count != 0,
            ProcessingStatus = "all-ok",
        };

        return true;
    }

    /// <summary>Common to Firely version.</summary>
    /// <exception cref="ArgumentOutOfRangeException">Thrown when one or more arguments are outside the
    ///  required range.</exception>
    /// <param name="v">The SupportedFhirVersions to process.</param>
    /// <returns>A FHIRVersion.</returns>
    private FHIRVersion CommonToFirelyVersion(FhirReleases.FhirSequenceCodes v)
    {
        switch (v)
        {
            case FhirReleases.FhirSequenceCodes.R4:
                return FHIRVersion.N4_0_1;

            case FhirReleases.FhirSequenceCodes.R4B:
                return FHIRVersion.N4_3_0;

            case FhirReleases.FhirSequenceCodes.R5:
                return FHIRVersion.N5_0_0;

            default:
                throw new ArgumentOutOfRangeException(nameof(v), $"Unsupported FHIR version: {v}");
        }
    }

    private static string fhirUrlToSmart(string url)
    {
        if (url.Contains("/fhir/"))
        {
            return url.Replace("/fhir/", "/_smart/");
        }

        if (url.EndsWith("/fhir"))
        {
            return url[..^5] + "/_smart";
        }

        return url.EndsWith('/') ? url + "_smart" : url + "/_smart";
    }

    private CapabilityStatement GetCapabilities(FhirRequestContext? ctx)
    {
        if (_capabilitiesAreStale || (ctx?.Forwarded is not null))
        {
            return generateCapabilities(ctx);
        }

        // bypass read to avoid instance read hooks (firing meta hooks)
        return (CapabilityStatement)((IReadOnlyDictionary<string, Hl7.Fhir.Model.Resource>)_store["CapabilityStatement"])[_capabilityStatementId].DeepCopy();
    }

    /// <summary>Updates the current capabilities of this store.</summary>
    /// <param name="ctx">  The request context.</param>
    /// <returns>The capability statement.</returns>
    private CapabilityStatement generateCapabilities(FhirRequestContext? ctx)
    {
        string root = getBaseUrl(ctx);
        string smartRoot = fhirUrlToSmart(root);

        CapabilityStatement cs = new()
        {
            Id = _capabilityStatementId,
            Url = $"{root}/CapabilityStatement/{_capabilityStatementId}",
            Name = "Capabilities" + _config.FhirVersion,
            Status = PublicationStatus.Active,
            Date = DateTimeOffset.Now.ToFhirDateTime(),
            Kind = CapabilityStatementKind.Instance,
            Software = new()
            {
                Name = "fhir-candle",
                Version = @GetType()?.Assembly?.GetName()?.Version?.ToString() ?? "0.0.0.0",
            },
            Implementation = new()
            {
                Description = "fhir-candle: A FHIR Server for testing and development",
                Url = "https://github.com/FHIR/fhir-candle",
            },
            FhirVersion = CommonToFirelyVersion(_config.FhirVersion),
            Format = _config.SupportedFormats,
            Rest = new(),
        };

        // start building our rest component
        // commented-out capabilities are ones that are not yet implemented
        CapabilityStatement.RestComponent restComponent = new()
        {
            Mode = CapabilityStatement.RestfulCapabilityMode.Server,
            Resource = new(),
            Interaction = new()
            {
                new() { Code = Hl7.Fhir.Model.CapabilityStatement.SystemRestfulInteraction.Batch },
                //new() { Code = Hl7.Fhir.Model.CapabilityStatement.SystemRestfulInteraction.HistorySystem },
                new() { Code = Hl7.Fhir.Model.CapabilityStatement.SystemRestfulInteraction.SearchSystem },
                new()
                {
                    Code = Hl7.Fhir.Model.CapabilityStatement.SystemRestfulInteraction.Transaction,
                    Documentation = "Transactions are non-atomic and have no general rollback. " +
                        "Authorization and required-body checks can prevent execution; failures during execution can leave earlier writes in place.",
                },
            },
            //SearchParam = new(),      // search parameters are expanded out to each resource
            Operation = _operations.Values
                    .Where(o => o.AllowSystemLevel)
                    .Select(o => new CapabilityStatement.OperationComponent()
                    {
                        Name = o.OperationName,
                        Definition = o.CanonicalByFhirVersion[_config.FhirVersion],
                    }).ToList(),
            //Compartment = new(),
        };

        string securityCodeSystemUrl = _config.FhirVersion switch
        {
            FhirReleases.FhirSequenceCodes.R4 => "http://terminology.hl7.org/CodeSystem/restful-security-service",
            FhirReleases.FhirSequenceCodes.R4B => "http://terminology.hl7.org/CodeSystem/restful-security-service",
            FhirReleases.FhirSequenceCodes.R5 => "http://hl7.org/fhir/restful-security-service",
            _ => "http://hl7.org/fhir/restful-security-service",
        };

        if (_config.SmartRequired || _config.SmartAllowed)
        {
            restComponent.Security = new()
            {
                Cors = true,
                Service = new() { new CodeableConcept(securityCodeSystemUrl, "SMART-on-FHIR") },
            };

            Extension ext = new()
            {
                Url = "http://fhir-registry.smarthealthit.org/StructureDefinition/oauth-uris",
                Extension = new()
                {
                    new Extension("token", new FhirUri($"{smartRoot}/token")),
                    new Extension("authorize", new FhirUri($"{smartRoot}/authorize")),
                    new Extension("register", new FhirUri($"{smartRoot}/register")),
                    new Extension("manage", new FhirUri($"{smartRoot}/clients")),
                }
            };

            restComponent.Security.Extension.Add(ext);
        }

        // add our resources
        foreach ((string resourceName, IVersionedResourceStore resourceStore) in _store)
        {
            // commented-out capabilities are ones that are not yet implemented
            CapabilityStatement.ResourceComponent rc = new()
            {
                Type = resourceName,
                Interaction = new()
                {
                    new() { Code = CapabilityStatement.TypeRestfulInteraction.Create },
                    new() { Code = CapabilityStatement.TypeRestfulInteraction.Delete },
                    //new() { Code = Hl7.Fhir.Model.CapabilityStatement.TypeRestfulInteraction.HistoryInstance },
                    //new() { Code = Hl7.Fhir.Model.CapabilityStatement.TypeRestfulInteraction.HistoryType },
                    //new() { Code = Hl7.Fhir.Model.CapabilityStatement.TypeRestfulInteraction.Patch },
                    new() { Code = CapabilityStatement.TypeRestfulInteraction.Read },
                    new() { Code = CapabilityStatement.TypeRestfulInteraction.SearchType },
                    new() { Code = CapabilityStatement.TypeRestfulInteraction.Update },
                    //new() { Code = Hl7.Fhir.Model.CapabilityStatement.TypeRestfulInteraction.Vread },
                },
                Versioning = CapabilityStatement.ResourceVersionPolicy.NoVersion,
                //ReadHistory = true,
                UpdateCreate = true,
                ConditionalCreate = true,
                ConditionalRead = CapabilityStatement.ConditionalReadStatus.FullSupport,
                ConditionalUpdate = true,
                //ConditionalPatch = true,
                ConditionalDelete = CapabilityStatement.ConditionalDeleteStatus.NotSupported,
                ReferencePolicy =
                [
                    CapabilityStatement.ReferenceHandlingPolicy.Literal,
                    CapabilityStatement.ReferenceHandlingPolicy.Logical,
                    //CapabilityStatement.ReferenceHandlingPolicy.Resolves,
                    //CapabilityStatement.ReferenceHandlingPolicy.Enforced,
                    CapabilityStatement.ReferenceHandlingPolicy.Local,
                ],
                SearchInclude = resourceStore.GetSearchIncludes(),
                SearchRevInclude = resourceStore.GetSearchRevIncludes(),
                SearchParam = resourceStore.GetSearchParamDefinitions().Select(sp => new CapabilityStatement.SearchParamComponent()
                    {
                        Name = sp.Name,
                        Definition = sp.Url,
                        Type = sp.Type,
                        Documentation = string.IsNullOrEmpty(sp.Description) ? null : sp.Description,
                    }).ToList(),
                Operation = _operations.Values
                    .Where(o =>
                        (o.AllowInstanceLevel || o.AllowResourceLevel) &&
                        ((!o.SupportedResources.Any()) ||
                          o.SupportedResources.Contains(resourceName) ||
                          o.SupportedResources.Contains("Resource") ||
                          o.SupportedResources.Contains("DomainResource")))
                    .Select(o => new CapabilityStatement.OperationComponent()
                    {
                        Name = o.OperationName,
                        Definition = o.CanonicalByFhirVersion[_config.FhirVersion],
                    }).ToList(),
            };

            // add our resource component
            restComponent.Resource.Add(rc);
        }

        // add our rest component to the capability statement
        cs.Rest.Add(restComponent);

        // update our current capabilities
        if (root == _config.BaseUrl)
        {
            ((ResourceStore<CapabilityStatement>)_store["CapabilityStatement"]).InstanceUpdate(
                cs,
                true,
                string.Empty,
                string.Empty,
                _protectedResources,
                out _,
                out _,
                generatedCache: true);
            _capabilitiesAreStale = false;
        }

        return cs;
    }

    private record class TransactionResourceInfo
    {
        public required string FullUrl { get; init; }

        public required string OriginalId { get; init; }

        public required string NewId { get; init; }

        public required bool IsRoot { get; init; }
    }

    private record class TransactionReferenceInfo
    {
        public required string FullUrl { get; init; }

        public required string ReferenceLiteral { get; init; }

        public required string ReferenceLiteralFragment { get; init; }

        public required string IdentifierSystem { get; init; }

        public required string IdentifierValue { get; init; }

        public string LocalReference { get; set; } = string.Empty;
    }

    private record class TransactionResourceIdLookupRec
    {
        public required string FullUrl { get; init; }
        public required string? OriginalId { get; init; }
        public required string Id { get; init; }

        public required string ResourceType { get; init; }
        public required List<string> Identifiers { get; init; }
    }

    private List<TransactionResourceIdLookupRec> buildTransactionResourceLookup(
        Bundle bundle,
        IReadOnlyList<TransactionIdentityReservation> reservations)
    {
        if (bundle.Type != Bundle.BundleType.Transaction)
        {
            return [];
        }

        int _identifierCount = 0;
        HashSet<string> _identifiers = [];

        List<TransactionResourceIdLookupRec> lookupRecs = [];

        foreach (TransactionIdentityReservation reservation in reservations)
        {
            Bundle.EntryComponent entry = bundle.Entry[reservation.InputIndex];
            List<string> identifiers;

            if (entry.Resource is IIdentifiable<List<Identifier>> irl)
            {
                identifiers = irl.Identifier.Select(i => i.System + "|" + i.Value).ToList();

                foreach (string id in identifiers)
                {
                    if (_identifiers.Add(id))
                    {
                        _identifierCount++;
                    }
                }
            }
            else if (entry.Resource is IIdentifiable<Identifier> ir)
            {
                identifiers = [ir.Identifier.System + "|" + ir.Identifier.Value];

                if (_identifiers.Add(identifiers[0]))
                {
                    _identifierCount++;
                }
            }
            else
            {
                identifiers = [];
            }

            lookupRecs.Add(new()
            {
                // Bind originals now: ancestor or earlier nested preparation may have changed an aliased object.
                OriginalId = entry.Resource!.Id,
                FullUrl = entry.FullUrl!,
                Id = reservation.Id,
                ResourceType = entry.Resource.TypeName,
                Identifiers = identifiers,
            });
        }

        return lookupRecs;
    }

    private void fixTransactionBundleReferences(
        FhirRequestContext ctx,
        Bundle bundle,
        List<TransactionResourceIdLookupRec> transactionIdRecs)
    {
        if (bundle.Type != Bundle.BundleType.Transaction)
        {
            return;
        }

        // build lookups we need for fixing references
        ILookup<string, TransactionResourceIdLookupRec> fullUrlLookup = transactionIdRecs.ToLookup(r => r.FullUrl);
        ILookup<string, TransactionResourceIdLookupRec> originalIdLookup = transactionIdRecs.Where(r => !string.IsNullOrEmpty(r.OriginalId)).ToLookup(r => r.OriginalId!);
        ILookup<string, TransactionResourceIdLookupRec> identifierLookup = transactionIdRecs
            .SelectMany(r => r.Identifiers.Select(i => (i, r)))
            .ToLookup(r => r.i, r => r.r);

        // iterate across the bundle entries
        foreach (Bundle.EntryComponent entry in bundle.Entry)
        {
            if (entry.Request is null)
            {
                continue;
            }

            // check the URL to see if there is a reference to fix
            string? remappedUrl = RemapTransactionInstanceRequestUrl(ctx, entry, originalIdLookup);
            if (remappedUrl != entry.Request.Url)
            {
                entry.Request.Url = remappedUrl;
            }

            // if there is no resource, there is nothing else to check on this entry
            if (entry.Resource is null)
            {
                continue;
            }

            // fix the references in this resource
            fixTransactionEntryReferencesRecurse(entry.FullUrl!, entry.Resource, fullUrlLookup, originalIdLookup, identifierLookup, true);
        }
    }

    private void fixTransactionEntryReferencesRecurse(
        string entryFullUrl,
        object o,
        ILookup<string, TransactionResourceIdLookupRec> fullUrlLookup,
        ILookup<string, TransactionResourceIdLookupRec> originalIdLookup,
        ILookup<string, TransactionResourceIdLookupRec> identifierLookup,
        bool isRoot = false)
    {
        if (o is null)
        {
            return;
        }

        switch (o)
        {
            case XHtml narrative:
                {
                    // TODO: we are supposed to replace all id's here.. this will NOT be performant...
                }
                return;

            case PrimitiveType pt:
                return;

            case Hl7.Fhir.Model.Resource resource:
                {
                    // check if we are the root and there is an entry for this url
                    if (isRoot && fullUrlLookup.Contains(entryFullUrl))
                    {
                        resource.Id = fullUrlLookup[entryFullUrl].First().Id;
                    }

                    // iterate across all the child elements of the resource
                    foreach ((string name, object child) in resource.EnumerateElements())
                    {
                        fixTransactionEntryReferencesRecurse(
                            entryFullUrl,
                            child,
                            fullUrlLookup,
                            originalIdLookup,
                            identifierLookup,
                            false);
                    }

                    return;
                }

            case Hl7.Fhir.Model.ResourceReference rr:
                {
                    TransactionResourceIdLookupRec? match = null;

                    // if we have a literal reference, see if it is in the bundle or store already
                    if (!string.IsNullOrEmpty(rr.Reference))
                    {
                        match = fullUrlLookup[rr.Reference].FirstOrDefault();
                        if (match is not null)
                        {
                            rr.Reference = match.ResourceType + "/" + match.Id;
                            return;
                        }

                        match = originalIdLookup[rr.Reference].FirstOrDefault();
                        if (match is not null)
                        {
                            rr.Reference = match.ResourceType + "/" + match.Id;
                            return;
                        }

                        match = identifierLookup[rr.Reference].FirstOrDefault();
                        if (match is not null)
                        {
                            rr.Reference = match.ResourceType + "/" + match.Id;
                            return;
                        }

                        if (_store.TryGetValue(rr.Reference.Split('/')[0], out IVersionedResourceStore? rs) &&
                            rs.TryGetValue(rr.Reference, out object? local) &&
                            (local is Resource referenceResource))
                        {
                            rr.Reference = referenceResource.TypeName + "/" + referenceResource.Id;
                            return;
                        }

                        if (!string.IsNullOrEmpty(rr.Type) &&
                            !string.IsNullOrEmpty(rr.Reference) &&
                            _store.TryGetValue(rr.Type, out rs) &&
                            rs.TryGetValue(rr.Reference, out local) &&
                            (local is Resource typedResource))
                        {
                            rr.Reference = typedResource.TypeName + "/" + typedResource.Id;
                            return;
                        }
                    }

                    int queryStartIndex = rr.Reference?.IndexOf('?') ?? -1;

                    // check for search-style references
                    if (queryStartIndex != -1)
                    {
                        string queryResourceType = rr.Reference![..queryStartIndex];

                        if (_store.TryGetValue(queryResourceType, out IVersionedResourceStore? rs))
                        {
                            // parse the search parameters
                            ParsedSearchParameter[] parameters = ParsedSearchParameter.Parse(
                                rr.Reference[queryStartIndex..],
                                this,
                                rs,
                                queryResourceType);

                            ParsedSearchParameter? identifierParameter = parameters.FirstOrDefault(psp => psp.Name == "identifier");

                            // if we have ONLY an identifier, we can search against unprocessed bundle contents
                            if ((identifierParameter?.Values.Length == 1))
                            {
                                match = identifierLookup[identifierParameter.Values[0]].FirstOrDefault();
                                if (match is not null)
                                {
                                    rr.Reference = match.ResourceType + "/" + match.Id;
                                    rr.Type = match.ResourceType;
                                    return;
                                }
                            }

                            // search against the current store contents
                            List<Resource> results = rs.TypeSearch(parameters).ToList();
                            if (results.Count == 1)
                            {
                                rr.Reference = results[0].TypeName + "/" + results[0].Id;
                                rr.Type = results[0].TypeName;
                                return;
                            }

                            // see if we can make this an identifier-based reference
                            if ((identifierParameter is not null) &&
                                (identifierParameter.Values.Length == 1) &&
                                (identifierParameter.ValueFhirCodes?.Length == 1))
                            {
                                rr.Identifier = new()
                                {
                                    System = identifierParameter.ValueFhirCodes[0].System,
                                    Value = identifierParameter.ValueFhirCodes[0].Value,
                                };
                                rr.Type = queryResourceType;
                                rr.Reference = null;
                                return;
                            }
                        }
                    }

                    // check for a specified identifier
                    if (rr.Identifier is not null)
                    {
                        match = identifierLookup[rr.Identifier.System + "|" + rr.Identifier.Value].FirstOrDefault();
                        if (match is not null)
                        {
                            rr.Reference = match.ResourceType + "/" + match.Id;
                            return;
                        }
                    }

                    // check for a fragment reference literal
                    if (!string.IsNullOrEmpty(rr.Reference) && rr.Reference.Contains('#'))
                    {
                        string[] parts = rr.Reference.Split('#');
                        if (parts.Length == 2)
                        {
                            match = fullUrlLookup[parts[0]].FirstOrDefault();
                            if (match is not null)
                            {
                                rr.Reference = match.ResourceType + "/" + match.Id + "#" + parts[1];
                                return;
                            }
                            match = originalIdLookup[parts[0]].FirstOrDefault();
                            if (match is not null)
                            {
                                rr.Reference = match.ResourceType + "/" + match.Id + "#" + parts[1];
                                return;
                            }
                            match = identifierLookup[parts[0]].FirstOrDefault();
                            if (match is not null)
                            {
                                rr.Reference = match.ResourceType + "/" + match.Id + "#" + parts[1];
                                return;
                            }
                        }
                    }

                    //// TODO: this should probably promote to an OperationOutcome and fail the transaction
                    //// log a warning
                    //Console.WriteLine($"fixTransactionEntryReferencesRecurse <<< {entryFullUrl} contains unreconcilable reference! literal: {rr.Reference}, identifier: {rr.Identifier}");

                    return;
                }

            case Hl7.Fhir.Model.Base b:
                foreach ((string name, object child) in b.EnumerateElements())
                {
                    fixTransactionEntryReferencesRecurse(
                        entryFullUrl,
                        child,
                        fullUrlLookup,
                        originalIdLookup,
                        identifierLookup,
                        false);
                }
                break;
        }
    }

    /// <summary>Process the transaction.</summary>
    /// <param name="transaction">The transaction.</param>
    /// <param name="response">   The response.</param>
    private void ProcessTransaction(
        FhirRequestContext ctx,
        Bundle transaction,
        Bundle response,
        BundleAdmissionScope? approvedScope = null)
    {
        // Reserve once at execution, then bind originals from the current shared objects.
        IReadOnlyList<TransactionIdentityReservation> reservations = ReserveTransactionIdentities(transaction);
        List<TransactionResourceIdLookupRec> idRecs = buildTransactionResourceLookup(transaction, reservations);

        // fix all the references
        fixTransactionBundleReferences(ctx, transaction, idRecs);

        // Process DELETE, POST, PUT/PATCH, GET/HEAD, then the legacy missing-request tail.
        foreach (TransactionEntryOccurrence occurrence in EnumerateTransactionEntryOccurrences(transaction))
        {
            Bundle.EntryComponent entry = occurrence.Entry;
            if (entry.Request is not null)
            {
                processEntry(occurrence);
                continue;
            }

            response.Entry.Add(new Bundle.EntryComponent()
            {
                FullUrl = entry.FullUrl,
                Response = new Bundle.ResponseComponent()
                {
                    Status = getResponseStatus(HttpStatusCode.BadRequest),
                    Outcome = SerializationUtils.BuildOutcomeForRequest(
                        HttpStatusCode.BadRequest,
                        "Entry is missing a request",
                        OperationOutcome.IssueType.Required),
                },
            });
        }

        //// TODO: finish implementing transaction support
        //throw new NotImplementedException("Transaction support is not complete!");

        return;

        void processEntry(TransactionEntryOccurrence occurrence)
        {
            Bundle.EntryComponent entry = occurrence.Entry;
            bool opSuccess;
            FhirResponseContext opResponse;

            if (entry.Request is null)
            {
                response.Entry.Add(new()
                {
                    FullUrl = entry.FullUrl,
                    Response = new()
                    {
                        Status = getResponseStatus(HttpStatusCode.BadRequest),
                        Outcome = SerializationUtils.BuildOutcomeForRequest(
                            HttpStatusCode.UnprocessableEntity,
                            "Entry is missing a request",
                            OperationOutcome.IssueType.Required),
                    },
                });
                return;
            }

            FhirRequestContext entryCtx = CreateBundleEntryContext(ctx, entry, entry.Request.Url);

            if (entryCtx.Interaction is null)
            {
                response.Entry.Add(new()
                {
                    FullUrl = entry.FullUrl,
                    Response = new()
                    {
                        Status = getResponseStatus(HttpStatusCode.InternalServerError),
                        Outcome = SerializationUtils.BuildOutcomeForRequest(
                            HttpStatusCode.NotImplemented,
                            $"Request could not be parsed to known interaction: {entry.Request.Method} {entry.Request.Url}",
                            OperationOutcome.IssueType.NotSupported),
                    },
                });

                return;
            }

            // attempt the request specified (transactions have id's already created, so treat them as such)
            opSuccess = DispatchBundleEntry(entryCtx, approvedScope?.Entry(occurrence.InputIndex).ChildScope,
                out opResponse, serializeReturn: false, forceAllowExistingId: true);
            if (opSuccess)
            {
                response.Entry.Add(new()
                {
                    FullUrl = entry.FullUrl,
                    Resource = (Resource?)opResponse.Resource,
                    Response = new()
                    {
                        Status = getResponseStatus(opResponse.StatusCode ?? HttpStatusCode.OK),
                        Outcome = (Resource?)opResponse.Outcome,
                        Etag = string.IsNullOrEmpty(opResponse.ETag) ? null : opResponse.ETag,
                        LastModified = ((Resource?)opResponse.Resource)?.Meta?.LastUpdated ?? null,
                        Location = string.IsNullOrEmpty(opResponse.Location) ? null : opResponse.Location,
                    },
                });
            }
            else
            {
                if ((opResponse.Outcome is null) || (opResponse.Outcome is not OperationOutcome oo))
                {
                    oo = SerializationUtils.BuildOutcomeForRequest(
                            HttpStatusCode.NotImplemented,
                            $"Unsupported request: {entry.Request.Method} {entry.Request.Url}, parsed interaction: {entryCtx.Interaction}",
                            OperationOutcome.IssueType.NotSupported);
                }
                else
                {
                    oo.Issue.Add(new()
                    {
                        Severity = OperationOutcome.IssueSeverity.Error,
                        Code = OperationOutcome.IssueType.NotSupported,
                        Diagnostics = $"Unsupported request: {entry.Request.Method} {entry.Request.Url}, parsed interaction: {entryCtx.Interaction}",
                    });
                }

                response.Entry.Add(new()
                {
                    FullUrl = entry.FullUrl,
                    Response = new()
                    {
                        Status = getResponseStatus(opResponse.StatusCode ?? HttpStatusCode.InternalServerError),
                        Outcome = oo,
                    },
                });
            }

            return;
        }
    }

    /// <summary>Process a batch request.</summary>
    /// <param name="ctx">     The request context.</param>
    /// <param name="batch">   The batch.</param>
    /// <param name="response">The response.</param>
    private void ProcessBatch(
        FhirRequestContext ctx,
        Bundle batch,
        Bundle response,
        BundleAdmissionScope? approvedScope = null)
    {
        bool opSuccess;
        FhirResponseContext opResponse;

        for (int index = 0; index < batch.Entry.Count; index++)
        {
            Bundle.EntryComponent entry = batch.Entry[index];
            if (entry.Request is null)
            {
                response.Entry.Add(new()
                {
                    FullUrl = entry.FullUrl,
                    Response = new()
                    {
                        Status = getResponseStatus(HttpStatusCode.BadRequest),
                        Outcome = SerializationUtils.BuildOutcomeForRequest(
                            HttpStatusCode.UnprocessableEntity,
                            "Entry is missing a request",
                            OperationOutcome.IssueType.Required),
                    },
                });

                continue;
            }

            FhirRequestContext entryCtx = CreateBundleEntryContext(ctx, entry, entry.Request.Url);

            if (entryCtx.Interaction is null)
            {
                response.Entry.Add(new()
                {
                    FullUrl = entry.FullUrl,
                    Response = new()
                    {
                        Status = getResponseStatus(HttpStatusCode.InternalServerError),
                        Outcome = SerializationUtils.BuildOutcomeForRequest(
                            HttpStatusCode.NotImplemented,
                            $"Request could not be parsed to known interaction: {entry.Request.Method} {entry.Request.Url}",
                            OperationOutcome.IssueType.NotSupported),
                    },
                });

                continue;
            }

            // attempt the request specified
            opSuccess = DispatchBundleEntry(entryCtx, approvedScope?.Entry(index).ChildScope, out opResponse, false);
            if (opSuccess)
            {
                response.Entry.Add(new()
                {
                    FullUrl = entry.FullUrl,
                    Resource = (Resource?)opResponse.Resource,
                    Response = new()
                    {
                        Status = getResponseStatus(opResponse.StatusCode ?? HttpStatusCode.OK),
                        Outcome = (Resource?)opResponse.Outcome,
                        Etag = string.IsNullOrEmpty(opResponse.ETag) ? null : opResponse.ETag,
                        LastModified = ((Resource?)opResponse.Resource)?.Meta?.LastUpdated ?? null,
                        Location = string.IsNullOrEmpty(opResponse.Location) ? null : opResponse.Location,
                    },
                });
            }
            else
            {
                if ((opResponse.Outcome is null) || (opResponse.Outcome is not OperationOutcome oo))
                {
                    oo = SerializationUtils.BuildOutcomeForRequest(
                            HttpStatusCode.NotImplemented,
                            $"Unsupported request: {entry.Request.Method} {entry.Request.Url}, parsed interaction: {entryCtx.Interaction}",
                            OperationOutcome.IssueType.NotSupported);
                }
                else
                {
                    oo.Issue.Add(new OperationOutcome.IssueComponent()
                    {
                        Severity = OperationOutcome.IssueSeverity.Error,
                        Code = OperationOutcome.IssueType.NotSupported,
                        Diagnostics = $"Unsupported request: {entry.Request.Method} {entry.Request.Url}, parsed interaction: {entryCtx.Interaction}",
                    });
                }

                response.Entry.Add(new Bundle.EntryComponent()
                {
                    FullUrl = entry.FullUrl,
                    Response = new Bundle.ResponseComponent()
                    {
                        Status = getResponseStatus(opResponse.StatusCode ?? HttpStatusCode.InternalServerError),
                        Outcome = oo,
                    },
                });
            }
        }
    }

    /// <summary>Registers that an instance has been created.</summary>
    /// <param name="resourceId">Identifier for the resource.</param>
    public void RegisterInstanceCreated(string resourceType, string resourceId)
    {
        EventHandler<StoreInstanceEventArgs>? handler = OnInstanceCreated;

        if (handler is not null)
        {
            handler(this, new()
            {
                ResourceId = resourceId,
                ResourceType = resourceType,
            });
        }
    }

    /// <summary>Registers that an instance has been updated.</summary>
    /// <param name="resourceId">Identifier for the resource.</param>
    public void RegisterInstanceUpdated(string resourceType, string resourceId)
    {
        EventHandler<StoreInstanceEventArgs>? handler = OnInstanceUpdated;

        if (handler is not null)
        {
            handler(this, new()
            {
                ResourceId = resourceId,
                ResourceType = resourceType,
            });
        }
    }

    /// <summary>Registers that an instance has been deleted.</summary>
    /// <param name="resourceType">Type of the resource.</param>
    /// <param name="resourceId">  Identifier for the resource.</param>
    public void RegisterInstanceDeleted(string resourceType, string resourceId)
    {
        EventHandler<StoreInstanceEventArgs>? handler = OnInstanceDeleted;

        if (handler is not null)
        {
            handler(this, new()
            {
                ResourceId = resourceId,
                ResourceType = resourceType,
            });
        }
    }

    private string getBaseUrl(FhirRequestContext? ctx)
    {
        return ctx?.RequestBaseUrl(_config.BaseUrl) ?? _config.BaseUrl;
    }

    private static string getResponseStatus(HttpStatusCode sc) => $"{(int)sc} {sc.ToString()}";

    /// <summary>
    /// Releases the unmanaged resources used by the
    /// FhirModelComparer.Server.Services.FhirManagerService and optionally releases the managed
    /// resources.
    /// </summary>
    /// <param name="disposing">True to release both managed and unmanaged resources; false to
    ///  release only unmanaged resources.</param>
    protected virtual void Dispose(bool disposing)
    {
        if (!_hasDisposed)
        {
            // dispose managed state (managed objects)
            if (disposing)
            {
                StopSubscriptionLifecycle();
                lock (_receiptGate)
                {
                    _receiptsStopped = true;
                    _receiptTimer?.Dispose();
                }

                foreach (IVersionedResourceStore rs in _store.Values)
                {
                    rs.Dispose();
                    //rs.OnChanged -= ResourceStore_OnChanged;
                }
            }

            _hasDisposed = true;
        }
    }

    /// <summary>
    /// Performs application-defined tasks associated with freeing, releasing, or resetting unmanaged
    /// resources.
    /// </summary>
    void IDisposable.Dispose()
    {
        // Do not change this code. Put cleanup code in 'Dispose(bool disposing)' method
        Dispose(disposing: true);
        GC.SuppressFinalize(this);
    }
}
