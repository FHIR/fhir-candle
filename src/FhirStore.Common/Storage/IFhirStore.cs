// <copyright file="IFhirStore.cs" company="Microsoft Corporation">
//     Copyright (c) Microsoft Corporation. All rights reserved.
//     Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// </copyright>

using FhirCandle.Models;
using System.Net;

namespace FhirCandle.Storage;

/// <summary>Interface for versioned store.</summary>
public interface IFhirStore : IDisposable, IReadOnlyDictionary<string, IResourceStore>
{
    /// <summary>Occurs when On Instance Created.</summary>
    event EventHandler<StoreInstanceEventArgs>? OnInstanceCreated;

    /// <summary>Occurs when On Instance Updated.</summary>
    event EventHandler<StoreInstanceEventArgs>? OnInstanceUpdated;

    /// <summary>Occurs when On Instance Deleted.</summary>
    event EventHandler<StoreInstanceEventArgs>? OnInstanceDeleted;

    /// <summary>Occurs when a Subscription or SubscriptionTopic resource has changed.</summary>
    event EventHandler<SubscriptionChangedEventArgs>? OnSubscriptionsChanged;

    /// <summary>Occurs when on Subscription.</summary>
    event EventHandler<SubscriptionSendEventArgs>? OnSubscriptionSendEvent;

    /// <summary>Occurs when a received subscription has changed.</summary>
    event EventHandler<ReceivedSubscriptionChangedEventArgs>? OnReceivedSubscriptionChanged;

    /// <summary>Occurs when on Subscription.</summary>
    event EventHandler<ReceivedSubscriptionEventArgs>? OnReceivedSubscriptionEvent;

    /// <summary>Registers the instance created.</summary>
    /// <param name="resourceType">Type of the resource.</param>
    /// <param name="resourceId">  Identifier for the resource.</param>
    void RegisterInstanceCreated(string resourceType, string resourceId);

    /// <summary>Registers the instance updated.</summary>
    /// <param name="resourceType">Type of the resource.</param>
    /// <param name="resourceId">  Identifier for the resource.</param>
    void RegisterInstanceUpdated(string resourceType, string resourceId);

    /// <summary>Registers the instance deleted.</summary>
    /// <param name="resourceType">Type of the resource.</param>
    /// <param name="resourceId">  Identifier for the resource.</param>
    void RegisterInstanceDeleted(string resourceType, string resourceId);

    /// <summary>Initializes this service.</summary>
    /// <param name="config">The configuration.</param>
    void Init(TenantConfiguration config);

    /// <summary>Loads a package.</summary>
    /// <param name="directive">         The directive.</param>
    /// <param name="directory">         Pathname of the directory.</param>
    /// <param name="packageSupplements">The package supplements.</param>
    /// <param name="includeExamples">   True to include, false to exclude the examples.</param>
    void LoadPackage(
        string directive,
        string directory,
        string packageSupplements,
        bool includeExamples);

    /// <summary>Gets a list of names of the loaded packages.</summary>
    HashSet<string> LoadedPackageDirectives { get; }

    /// <summary>Gets a list of identifiers of the loaded packages.</summary>
    HashSet<string> LoadedPackageIds { get; }

    /// <summary>Gets the loaded supplements.</summary>
    HashSet<string> LoadedSupplements { get; }

    /// <summary>Gets the configuration.</summary>
    TenantConfiguration Config { get; }

    /// <summary>Performs the interaction specified in the request.</summary>
    /// <param name="ctx">            The request context.</param>
    /// <param name="response">       [out] The response data.</param>
    /// <param name="serializeReturn">True to serialize return objects (resource and outcome).</param>
    /// <returns>True if it succeeds, false if it fails.</returns>
    bool PerformInteraction(
        FhirRequestContext ctx,
        out FhirResponseContext response,
        bool serializeReturn,
        bool forceAllowExistingId = false);

    /// <summary>Gets the metadata for this store.</summary>
    /// <param name="ctx">     The request context.</param>
    /// <param name="response">[out] The response data.</param>
    /// <returns>True if it succeeds, false if it fails.</returns>
    bool GetMetadata(
        FhirRequestContext ctx,
        out FhirResponseContext response);

    /// <summary>Instance read.</summary>
    /// <param name="ctx">     The request context.</param>
    /// <param name="response">[out] The response data.</param>
    /// <returns>True if it succeeds, false if it fails.</returns>
    bool InstanceRead(
        FhirRequestContext ctx,
        out FhirResponseContext response);

    /// <summary>Instance create.</summary>
    /// <param name="ctx">     The request context.</param>
    /// <param name="response">[out] The response data.</param>
    /// <returns>True if it succeeds, false if it fails.</returns>
    bool InstanceCreate(
        FhirRequestContext ctx,
        out FhirResponseContext response,
        bool forceAllowExistingId = false);

    /// <summary>Instance update.</summary>
    /// <param name="ctx">     The request context.</param>
    /// <param name="response">[out] The response data.</param>
    /// <returns>True if it succeeds, false if it fails.</returns>
    bool InstanceUpdate(
        FhirRequestContext ctx,
        out FhirResponseContext response);

    /// <summary>Instance delete.</summary>
    /// <param name="ctx">     The request context.</param>
    /// <param name="response">[out] The response data.</param>
    /// <returns>True if it succeeds, false if it fails.</returns>
    bool InstanceDelete(
        FhirRequestContext ctx,
        out FhirResponseContext response);

    /// <summary>Process a Batch or Transaction bundle.</summary>
    /// <param name="ctx">     The request context.</param>
    /// <param name="response">[out] The response data.</param>
    /// <returns>True if it succeeds, false if it fails.</returns>
    bool ProcessBundle(
        FhirRequestContext ctx,
        out FhirResponseContext response);

    /// <summary>System delete.</summary>
    /// <param name="ctx">     The request context.</param>
    /// <param name="response">[out] The response data.</param>
    /// <returns>True if it succeeds, false if it fails.</returns>
    bool SystemDelete(
        FhirRequestContext ctx,
        out FhirResponseContext response);

    /// <summary>Type delete (based on search).</summary>
    /// <param name="ctx">     The request context.</param>
    /// <param name="response">[out] The response data.</param>
    /// <returns>True if it succeeds, false if it fails.</returns>
    bool TypeDelete(
        FhirRequestContext ctx,
        out FhirResponseContext response);

    /// <summary>System search.</summary>
    /// <param name="ctx">     The request context.</param>
    /// <param name="response">[out] The response data.</param>
    /// <returns>True if it succeeds, false if it fails.</returns>
    bool SystemSearch(
        FhirRequestContext ctx,
        out FhirResponseContext response);

    /// <summary>Type search.</summary>
    /// <param name="ctx">     The request context.</param>
    /// <param name="response">[out] The response data.</param>
    /// <returns>A HttpStatusCode.</returns>
    bool TypeSearch(
        FhirRequestContext ctx,
        out FhirResponseContext response);

    /// <summary>System operation.</summary>
    /// <param name="ctx">     The request context.</param>
    /// <param name="response">[out] The response data.</param>
    /// <returns>True if it succeeds, false if it fails.</returns>
    bool SystemOperation(
        FhirRequestContext ctx,
        out FhirResponseContext response);

    /// <summary>Type operation.</summary>
    /// <param name="ctx">     The request context.</param>
    /// <param name="response">[out] The response data.</param>
    /// <returns>True if it succeeds, false if it fails.</returns>
    bool TypeOperation(
        FhirRequestContext ctx,
        out FhirResponseContext response);

    /// <summary>Instance operation.</summary>
    /// <param name="ctx">     The request context.</param>
    /// <param name="response">[out] The response data.</param>
    /// <returns>True if it succeeds, false if it fails.</returns>
    bool InstanceOperation(
        FhirRequestContext ctx,
        out FhirResponseContext response);

    /// <summary>Compartment search.</summary>
    /// <param name="ctx">     The request context.</param>
    /// <param name="response">[out] The response data.</param>
    /// <returns>A HttpStatusCode.</returns>
    bool CompartmentSearch(
        FhirRequestContext ctx,
        out FhirResponseContext response);

    /// <summary>Compartment search, restricted to a single resource type in the compartment.</summary>
    /// <param name="ctx">     The request context.</param>
    /// <param name="response">[out] The response data.</param>
    /// <returns>A HttpStatusCode.</returns>
    bool CompartmentTypeSearch(
        FhirRequestContext ctx,
        out FhirResponseContext response);

    /// <summary>
    /// Serialize one or more subscription events into the desired format and content level.
    /// </summary>
    /// <param name="subscriptionId">  The subscription id of the subscription the events belong to.</param>
    /// <param name="eventNumbers">    One or more event numbers to include.</param>
    /// <param name="notificationType">Type of notification (e.g., 'notification-event')</param>
    /// <param name="pretty">          If the output should be 'pretty' formatted.</param>
    /// <param name="contentType">     (Optional) Override for the content type specified in the
    ///  subscription.</param>
    /// <param name="contentLevel">    (Optional) Override for the content level specified in the
    ///  subscription.</param>
    /// <returns>A string.</returns>
    string SerializeSubscriptionEvents(
        string subscriptionId,
        IEnumerable<long> eventNumbers,
        string notificationType,
        bool pretty,
        string contentType = "",
        string contentLevel = "");

    /// <summary>Attempts to serialize to subscription.</summary>
    /// <param name="subscriptionInfo">Information describing the subscription.</param>
    /// <param name="serialized">      [out] The serialized.</param>
    /// <param name="pretty">          If the output should be 'pretty' formatted.</param>
    /// <param name="destFormat">      (Optional) Destination format.</param>
    /// <returns>True if it succeeds, false if it fails.</returns>
    bool TrySerializeToSubscription(
        ParsedSubscription subscriptionInfo,
        out string serialized,
        bool pretty,
        string destFormat = "");

    /// <summary>Attempts to serialize to subscription.</summary>
    /// <param name="parsed">      Information describing the subscription.</param>
    /// <param name="subscription">[out] The serialized.</param>
    /// <returns>True if it succeeds, false if it fails.</returns>
    bool TryGetSubscription(
        ParsedSubscription parsed,
        out object? subscription);

    /// <summary>Change subscription status.</summary>
    /// <param name="id">    [out] The identifier.</param>
    /// <param name="status">The status.</param>
    void ChangeSubscriptionStatus(string id, string status);

    /// <summary>
    /// Admits current revision-bound delivery and starts its transport synchronously under lifecycle
    /// protection. The bounded starter must invoke the actual operation without preparation awaits,
    /// queue hops, store/manager re-entry, or callbacks. Await the returned task outside all locks.
    /// Completion bookkeeping is fenced to the same eligible revision; stale work is suppressed.
    /// </summary>
    /// <param name="args">Work with an identity and revision captured by value.</param>
    /// <param name="startTransport">The bounded synchronous transport starter.</param>
    /// <param name="deliveryTask">The observed, lifecycle-fenced completion task.</param>
    /// <returns>Whether the starter was invoked.</returns>
    bool TryDispatchSubscriptionNotification(
        SubscriptionSendEventArgs args,
        Func<Task<SubscriptionNotificationOutcome>> startTransport,
        out Task<SubscriptionNotificationOutcome> deliveryTask);

    /// <summary>Activates only the original, still-current and unexpired requested handshake.</summary>
    /// <param name="args">The successfully delivered handshake's captured identity/revision.</param>
    /// <returns>Whether the requested lifecycle was activated.</returns>
    bool TryCompleteSubscriptionHandshake(SubscriptionSendEventArgs args);

    /// <summary>
    /// Registers a new compartment definition in the FHIR store.
    /// </summary>
    /// <param name="compartmentDefinition">The compartment definition to register.</param>
    /// <returns>True if the compartment definition was successfully registered; otherwise, false.</returns>
    bool RegisterCompartmentDefinition(object compartmentDefinition);

    /// <summary>
    /// Removes a compartment definition from the store.
    /// </summary>
    void RemoveCompartmentDefinition(string compartmentType);

    /// <summary>Supports resource.</summary>
    /// <param name="resourceName">Name of the resource.</param>
    /// <returns>True if it succeeds, false if it fails.</returns>
    bool SupportsResource(string resourceName);

    /// <summary>
    /// Determines whether a type-level operation can be invoked on a resource type. True for any
    /// type with a REST store, and also for a resource type without one when the operation is
    /// defined for every resource type (e.g., <c>POST [base]/Parameters/$validate</c>).
    /// </summary>
    /// <param name="resourceName"> Name of the resource type.</param>
    /// <param name="operationName">Name of the operation, including the leading '$'.</param>
    /// <returns>True if the type-level operation can be dispatched.</returns>
    bool SupportsTypeOperation(string resourceName, string operationName) => SupportsResource(resourceName);

    /// <summary>Attempts to get resource information.</summary>
    /// <param name="resource">    The resource.</param>
    /// <param name="resourceName">[out] Name of the resource.</param>
    /// <param name="id">          [out] The identifier.</param>
    /// <returns>True if it succeeds, false if it fails.</returns>
    bool TryGetResourceInfo(object resource, out string resourceName, out string id);

    /// <summary>Gets the supported resources.</summary>
    IEnumerable<string> SupportedResources { get; }

    /// <summary>Gets the current topics.</summary>
    IEnumerable<ParsedSubscriptionTopic> CurrentTopics { get; }

    /// <summary>Gets the current subscriptions.</summary>
    IEnumerable<ParsedSubscription> CurrentSubscriptions { get; }

    /// <summary>Gets a detached, read-only snapshot of receipts inside the retention window.</summary>
    IReadOnlyDictionary<string, IReadOnlyList<ParsedSubscriptionStatus>> ReceivedNotifications { get; }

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
    List<(string ResourceName, string? Name, string? Code, string? Description, string? SearchType)> GetSearchParameters(string? resourceName);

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
    (string Message, List<(string SpName, string SpValue, bool IsOk, string Message)> Results) ValidateTypeSearchRequest(
            string resourceType,
            string searchString);
}
