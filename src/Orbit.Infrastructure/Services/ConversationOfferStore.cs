using Microsoft.EntityFrameworkCore;
using System.Text.Json;
using Orbit.Domain.Entities;
using Orbit.Domain.Interfaces;
using Orbit.Domain.Models;
using Orbit.Infrastructure.Persistence;

namespace Orbit.Infrastructure.Services;

public sealed class ConversationOfferStore(OrbitDbContext db, IEncryptionService encryption) : IConversationOfferStore
{
    public async Task<IReadOnlyList<AiOfferFact>> IssuedAsync(Guid userId, Guid conversationId, CancellationToken ct) =>
        (await db.ConversationOffers.AsNoTracking().Where(offer => offer.UserId == userId
            && offer.ConversationId == conversationId && !offer.Dismissed)
            .OrderBy(offer => offer.Id).Take(100).Select(offer => offer.DefinitionJson).ToListAsync(ct))
            .Select(json => JsonSerializer.Deserialize<AiOfferFact>(json)).OfType<AiOfferFact>().ToArray();

    public async Task<AiOfferFact?> FindIssuedAsync(Guid userId, Guid conversationId, string key, CancellationToken ct)
    {
        var json = await db.ConversationOffers.AsNoTracking().Where(offer => offer.UserId == userId
            && offer.ConversationId == conversationId && offer.OfferKey == key && !offer.Dismissed)
            .Select(offer => offer.DefinitionJson).SingleOrDefaultAsync(ct);
        return json is null ? null : JsonSerializer.Deserialize<AiOfferFact>(json);
    }

    public async Task<IReadOnlySet<string>> DismissedAsync(Guid userId, Guid conversationId, CancellationToken ct) =>
        (await db.ConversationOffers.AsNoTracking().Where(offer => offer.UserId == userId
            && offer.ConversationId == conversationId && offer.Dismissed)
            .Select(offer => offer.OfferKey).ToListAsync(ct)).ToHashSet(StringComparer.Ordinal);

    public async Task IssueAsync(Guid userId, Guid conversationId, AiOfferFact fact, CancellationToken ct)
    {
        var created = ConversationOffer.Create(userId, conversationId, fact.Action.OfferKey, fact);
        if (created.IsFailure) throw new ArgumentException(created.Error);
        var offer = created.Value;
        var definition = encryption.Encrypt(offer.DefinitionJson);
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO "ConversationOffers" ("Id", "UserId", "ConversationId", "OfferKey", "DefinitionJson", "Dismissed")
            VALUES ({offer.Id}, {offer.UserId}, {offer.ConversationId}, {offer.OfferKey}, {definition}, FALSE)
            ON CONFLICT ("UserId", "ConversationId", "OfferKey") DO UPDATE
            SET "DefinitionJson" = EXCLUDED."DefinitionJson" WHERE NOT "ConversationOffers"."Dismissed"
            """, ct);
    }

    public async Task DismissAsync(Guid userId, Guid conversationId, IReadOnlyList<string> keys, CancellationToken ct)
    {
        var offers = keys.Distinct(StringComparer.Ordinal).Select(key =>
        {
            var created = ConversationOffer.Create(userId, conversationId, key);
            return created.IsFailure ? throw new ArgumentException(created.Error) : created.Value;
        }).ToList();
        if (offers.Count == 0) return;
        var ids = offers.Select(offer => offer.Id).ToArray();
        var offerKeys = offers.Select(offer => offer.OfferKey).ToArray();
        var definition = encryption.Encrypt(offers[0].DefinitionJson);
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO "ConversationOffers" ("Id", "UserId", "ConversationId", "OfferKey", "DefinitionJson", "Dismissed")
            SELECT item."Id", {userId}, {conversationId}, item."OfferKey", {definition}, TRUE
            FROM unnest({ids}, {offerKeys}) AS item("Id", "OfferKey")
            WHERE EXISTS (SELECT 1 FROM "ConversationTurns" turn WHERE turn."UserId" = {userId} AND turn."ConversationId" = {conversationId})
                OR EXISTS (SELECT 1 FROM "ConversationOffers" existing WHERE existing."UserId" = {userId} AND existing."ConversationId" = {conversationId})
            ON CONFLICT ("UserId", "ConversationId", "OfferKey") DO UPDATE SET "Dismissed" = TRUE
            """, ct);
    }
}
