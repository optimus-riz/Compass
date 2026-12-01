#if COMPASS_OPENAPI
using System.Reflection;
using System.Text.RegularExpressions;
using Compass.Api.Controllers;
using Compass.Api.Security;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc.ApiExplorer;
using Microsoft.AspNetCore.Mvc.Controllers;
using Microsoft.OpenApi.Models;
using Scalar.AspNetCore;
using Swashbuckle.AspNetCore.SwaggerGen;

namespace Compass.Api;

/// <summary>
/// API reference: OpenAPI documents (Swashbuckle) and the Scalar page that shows them at /docs
/// (/scalar, its old address, redirects there).
/// <list type="bullet">
/// <item><c>v1</c> (/openapi/v1.json), served everywhere: what customers and partners use (sending, inbox,
/// their own account and webhook, the partner API, lookup).</item>
/// <item><c>full</c> (/openapi/full.json), Development only: everything, including the admin API and the
/// endpoint the AS4 gateway calls. In other environments it does not exist (404).</item>
/// </list>
/// </summary>
internal static class ApiDocs
{
    public const string Public = "v1";
    public const string Full = "full";

    /// <summary>Address of the API reference page.</summary>
    public const string PagePath = "/docs";

    /// <summary>Controllers in the public document; everything else is only in the full one.</summary>
    private static readonly HashSet<Type> PublicControllers =
        [typeof(InvoicesController), typeof(InboxController), typeof(MeController), typeof(PartnerController), typeof(LookupController)];

    /// <summary>Section names on the page, in this order.</summary>
    private static readonly Dictionary<Type, string> Tags = new()
    {
        [typeof(InvoicesController)] = "Sending",
        [typeof(InboxController)] = "Receiving (inbox)",
        [typeof(MeController)] = "Your account and webhook",
        [typeof(PartnerController)] = "Partner",
        [typeof(LookupController)] = "Network lookup",
        [typeof(AdminController)] = "Admin",
        [typeof(NetworkController)] = "AS4 gateway (internal)"
    };

    /// <summary>The key header each role signs in with, as an OpenAPI security scheme.</summary>
    private static readonly Dictionary<string, (string Scheme, string Header, string Description)> Keys = new()
    {
        [Roles.Customer] = ("CustomerKey", "X-Api-Key", "A customer's API key (cmp_test_… / cmp_live_…). Sends and receives for that customer."),
        [Roles.Partner] = ("PartnerKey", "X-Partner-Key", "A partner's key (cpk_test_… / cpk_live_…). Manages the partner's own customers."),
        [Roles.Admin] = ("AdminKey", "X-Admin-Key", "The Access Point operator's admin key. Never give it out."),
        [Roles.Gateway] = ("GatewayToken", "X-Gateway-Token", "Used only by the AS4 gateway.")
    };

    private const string Introduction = """
        REST API of Compass, an Access Point for the DBNAlliance e-invoicing network.

        **Authentication.** Every request carries one key in a header:

        | Header | Who | What it can do |
        |---|---|---|
        | `X-Api-Key` | a customer (merchant or buyer) | send invoices, read its inbox, set its webhook |
        | `X-Partner-Key` | a partner application | create and manage its own customers, receive their events on one webhook |

        To try a request on this page, open *Authentication*, enter the key, and press *Send*. Requests go to
        this server for real: on a live server they create real customers and send real invoices.

        **Events.** Compass POSTs events (`invoice.received`, `document.sent`, ...) to a webhook URL, signed with
        `X-Compass-Signature`. A partner's customers have no webhook of their own: their events go to the
        partner's webhook (`PUT /api/v1/partner/webhook`).
        """;

    public static void AddCompassApiDocs(this IServiceCollection services, bool includeFull)
    {
        services.AddEndpointsApiExplorer();
        services.AddSwaggerGen(o =>
        {
            o.SwaggerDoc(Public, new OpenApiInfo
            {
                Title = "Compass API (customers and partners)",
                Version = "v1",
                Description = Introduction
            });
            if (includeFull)
                o.SwaggerDoc(Full, new OpenApiInfo
                {
                    Title = "Compass API (full, Development only)",
                    Version = "v1",
                    Description = "Everything, including the admin API (`X-Admin-Key`) and the endpoint the AS4 gateway calls. " +
                                  "This document exists only in the Development environment.\n\n" + Introduction
                });

            o.DocInclusionPredicate((document, api) => document == Full ||
                (Controller(api) is { } c && PublicControllers.Contains(c)));
            o.TagActionsBy(api => [Controller(api) is { } c && Tags.TryGetValue(c, out var tag) ? tag : "Other"]);
            o.OrderActionsBy(api => $"{(Controller(api) is { } c ? Tags.Keys.ToList().IndexOf(c) : 99):D2} {api.RelativePath}");

            foreach (var (_, (scheme, header, description)) in Keys)
                o.AddSecurityDefinition(scheme, new OpenApiSecurityScheme
                {
                    Type = SecuritySchemeType.ApiKey, In = ParameterLocation.Header, Name = header, Description = description
                });
            // The /// comments first: the filters below work on the summaries they produce.
            var xml = Path.Combine(AppContext.BaseDirectory, $"{typeof(ApiDocs).Assembly.GetName().Name}.xml");
            if (File.Exists(xml)) o.IncludeXmlComments(xml, includeControllerXmlComments: true);
            o.OperationFilter<KeyRequirementFilter>();
            o.OperationFilter<ShortTitleFilter>();
            o.DocumentFilter<UnusedSchemesFilter>();

        });
    }

    public static void MapCompassApiDocs(this WebApplication app, bool includeFull)
    {
        app.UseSwagger(o => o.RouteTemplate = "openapi/{documentName}.json"); // /openapi/v1.json (+ /openapi/full.json)
        app.MapScalarApiReference(PagePath, o =>
        {
            o.WithTitle("Compass API")
             .WithOpenApiRoutePattern("/openapi/{documentName}.json")
             .AddDocument(Public, "Customers and partners", isDefault: true);
            if (includeFull) o.AddDocument(Full, "Full (Development only)");
            // Keep the page self-contained: no AI chat, no MCP link, no usage telemetry, and no developer toolbar
            // (its Share / Generate SDK / Deploy buttons work through scalar.com).
            o.DisableAgent().DisableMcp().DisableTelemetry().HideDeveloperTools();
        }).AllowAnonymous();

        // The page used to be at /scalar: keep old links and bookmarks working.
        app.MapGet("/scalar/{**rest}", (string? rest) => Results.Redirect($"{PagePath}/{rest}", permanent: true))
           .AllowAnonymous().ExcludeFromDescription();
    }

    private static Type? Controller(ApiDescription api) =>
        (api.ActionDescriptor as ControllerActionDescriptor)?.ControllerTypeInfo.AsType();

    /// <summary>Marks each operation with the key(s) its [Authorize(Roles = ...)] accepts, so the page sends the right header.</summary>
    private sealed class KeyRequirementFilter : IOperationFilter
    {
        public void Apply(OpenApiOperation operation, OperationFilterContext context)
        {
            var roles = context.MethodInfo.GetCustomAttributes<AuthorizeAttribute>(true)
                .Concat(context.MethodInfo.DeclaringType?.GetCustomAttributes<AuthorizeAttribute>(true) ?? [])
                .Concat(Controller(context.ApiDescription)?.GetCustomAttributes<AuthorizeAttribute>(true) ?? [])
                .SelectMany(a => (a.Roles ?? "").Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
                .Distinct();
            foreach (var role in roles)
            {
                if (!Keys.TryGetValue(role, out var key)) continue;
                if (context.DocumentName == Public && role is Roles.Admin or Roles.Gateway) continue; // not advertised publicly
                // Several requirements = any one of them (the lookup accepts a customer, partner or admin key).
                operation.Security.Add(new OpenApiSecurityRequirement
                {
                    [new OpenApiSecurityScheme { Reference = new OpenApiReference { Type = ReferenceType.SecurityScheme, Id = key.Scheme } }] = []
                });
            }
        }
    }

    /// <summary>
    /// The page uses the summary as the title. Keeps its first sentence there ("Send an invoice.") and moves the
    /// rest of the text below it, so the sidebar stays readable.
    /// </summary>
    private sealed class ShortTitleFilter : IOperationFilter
    {
        public void Apply(OpenApiOperation operation, OperationFilterContext context)
        {
            if (operation.Summary is null) return;
            var summary = Regex.Replace(operation.Summary, @"\s+", " ").Trim(); // the XML comment's line breaks
            // The first ". " that ends a sentence (not "e.g. " or "i.e. ").
            var end = Regex.Match(summary, @"(?<!\b(?:e\.g|i\.e))\. ");
            operation.Summary = end.Success ? summary[..(end.Index + 1)] : summary;
            if (!end.Success) return;
            var rest = summary[(end.Index + 2)..];
            operation.Description = string.IsNullOrEmpty(operation.Description) ? rest : rest + "\n\n" + operation.Description;
        }
    }

    /// <summary>
    /// Leaves out of a document the key types none of its operations use (so the public one shows no admin key),
    /// and lists the sections in a fixed order.
    /// </summary>
    private sealed class UnusedSchemesFilter : IDocumentFilter
    {
        public void Apply(OpenApiDocument document, DocumentFilterContext context)
        {
            var used = document.Paths.Values.SelectMany(p => p.Operations.Values)
                .SelectMany(op => op.Security).SelectMany(r => r.Keys).Select(s => s.Reference.Id).ToHashSet();
            foreach (var scheme in document.Components.SecuritySchemes.Keys.Where(k => !used.Contains(k)).ToList())
                document.Components.SecuritySchemes.Remove(scheme);

            // Sections in a fixed order (Sending first) rather than alphabetical.
            var present = document.Paths.Values.SelectMany(p => p.Operations.Values).SelectMany(op => op.Tags).Select(t => t.Name).ToHashSet();
            document.Tags = Tags.Values.Where(present.Contains).Select(name => new OpenApiTag { Name = name }).ToList();
        }
    }
}
#endif
