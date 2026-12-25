#pragma warning disable OPENAI001

using System.ClientModel.Primitives;
using System.Text.Json;
using FluentAssertions;
using Microsoft.Extensions.Configuration;
using Orbit.Application.Chat;
using Orbit.Domain.Entities;
using Orbit.Domain.Models;
using Orbit.Infrastructure.AI;
using Orbit.Infrastructure.Configuration;
using OpenAI.Responses;

namespace Orbit.Infrastructure.Tests.AI;

public partial class AiInputBudgetTests
{
    private static string PlanOutput(AiToolCall call) => ModelReaderWriter.Write(ResponseItem.CreateFunctionCallItem(
        call.Id, call.Name, BinaryData.FromString(call.Args.GetRawText()))).ToString();
}
