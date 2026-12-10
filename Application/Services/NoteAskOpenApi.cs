using System;
using System.Collections.Generic;
using Microsoft.OpenApi.Any;
using Microsoft.OpenApi.Models;
using PikaNoteAPI.Application.Controllers;
using PikaNoteAPI.Infrastructure.Services.NoteAsk;
using Swashbuckle.AspNetCore.SwaggerGen;

namespace PikaNoteAPI.Application.Services;

public sealed class NoteAskOpenApi : IOperationFilter, ISchemaFilter
{
    public void Apply(OpenApiOperation operation, OperationFilterContext context)
    {
        if (context.MethodInfo.DeclaringType != typeof(NoteAskController)) return;
        operation.Summary = "Answer a question using current authorized notes in the selected bucket.";
        operation.Description = "NoteAsk v1; read-only, no tools or model selection. Cookie POSTs require an allowed Origin or Referer. " +
            "Request limit 8 KiB, trimmed question 1-500 characters. Incomplete coverage never means definitive no match.";
        operation.Tags = [new() { Name = "NoteAsk" }];
        operation.RequestBody = new()
        {
            Required = true,
            Content = new Dictionary<string, OpenApiMediaType>
            {
                ["application/json"] = new()
                {
                    Schema = context.SchemaGenerator.GenerateSchema(typeof(NoteAskRequest), context.SchemaRepository),
                    Example = new OpenApiObject
                    {
                        ["bucketId"] = new OpenApiString("00000000-0000-0000-0000-000000000001"),
                        ["question"] = new OpenApiString("Is there any note about WireGuard?")
                    }
                }
            }
        };
        operation.Security =
        [
            new() { [Scheme("UserBearer")] = Array.Empty<string>() },
            new() { [Scheme("UserCookie")] = Array.Empty<string>() }
        ];
        if (operation.Responses.TryGetValue("200", out var response))
            response.Content["application/json"].Example = new OpenApiObject
            {
                ["status"] = new OpenApiString("found"),
                ["answer"] = new OpenApiString("A matching note was found in the verified sources."),
                ["sources"] = new OpenApiArray { new OpenApiObject { ["title"] = new OpenApiString("Infrastructure configuration"), ["noteId"] = new OpenApiString("00000000-0000-0000-0000-000000000002") } },
                ["retrievalComplete"] = new OpenApiBoolean(true),
                ["traceId"] = new OpenApiString("opaque-id")
            };
    }

    public void Apply(OpenApiSchema schema, SchemaFilterContext context)
    {
        if (context.Type == typeof(NoteAskRequest))
        {
            schema.AdditionalPropertiesAllowed = false;
            schema.Required.UnionWith(["bucketId", "question"]);
        }
        if (context.Type == typeof(NoteAskResponse))
        {
            schema.AdditionalPropertiesAllowed = false;
            schema.Properties["status"].Enum =
                [new OpenApiString("found"), new OpenApiString("not_found"), new OpenApiString("uncertain")];
            schema.Properties["answer"].MaxLength = 600;
            schema.Properties["answer"].Description = "At most three grounded sentences.";
            schema.Properties["sources"].MaxItems = 4;
            schema.Required.UnionWith(["status", "answer", "sources", "retrievalComplete", "traceId"]);
        }
        if (context.Type == typeof(NoteAskSource))
        {
            schema.AdditionalPropertiesAllowed = false;
            schema.Properties["title"].MaxLength = 160;
            schema.Required.UnionWith(["title", "noteId"]);
        }
        if (context.Type == typeof(NoteAskError))
        {
            schema.AdditionalPropertiesAllowed = false;
            schema.Required.UnionWith(["code", "message", "traceId"]);
        }
    }

    private static OpenApiSecurityScheme Scheme(string id) => new()
    {
        Reference = new() { Type = ReferenceType.SecurityScheme, Id = id }
    };
}
