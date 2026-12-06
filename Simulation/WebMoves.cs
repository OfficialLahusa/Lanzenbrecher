using Common;
using Common.Actions;
using System.Numerics;
using System.Text.Json.Nodes;
using Action = Common.Actions.Action;

namespace Simulation
{
    /// <summary>
    /// The web client's moves: what the view lists of the human's legal moves (the board's placements with where they lie,
    /// the bank trades, the development cards, the answers to an open offer), and the move a description from the page names.
    /// The page sends a description ({"kind": "settlement", "index": 17}, {"kind": "discard", "cards": {...}}), not an index
    /// into a list, so a click on a view that is out of date never plays another move, and large choices like a discard
    /// aren't listed. A description is matched against the legal moves of the moment.
    /// </summary>
    public static class WebMoves
    {
        private static JsonArray Point(Vector2 p) => [Math.Round(p.X, 3), Math.Round(p.Y, 3)];

        private static string Name(ResourceCardType type) => type.ToString();

        public static JsonObject Legal(GameState state, int player)
        {
            List<Action> legal = state.HasEnded ? [] : LegalActionProvider.GetActionsForState(state, (sbyte)player);
            BoardLayout geometry = new(state.Board);
            JsonArray placements = [];
            foreach (Action action in legal)
            {
                JsonObject? placement = action switch
                {
                    FirstInitialSettlementAction a => Spot("settlement", a.IntersectionIndex, true),
                    SecondInitialSettlementAction a => Spot("settlement", a.IntersectionIndex, true),
                    SettlementAction a => Spot("settlement", a.IntersectionIndex, false),
                    CityAction a => Spot("city", a.IntersectionIndex, false),
                    FirstInitialRoadAction a => Edge(a.EdgeIndex, true),
                    SecondInitialRoadAction a => Edge(a.EdgeIndex, true),
                    RoadAction a => Edge(a.EdgeIndex, false),
                    RobberAction a => new JsonObject
                    {
                        ["kind"] = "robber",
                        ["index"] = a.TargetTileIndex,
                        ["victim"] = a.TargetPlayerIndex,
                        ["center"] = Point(geometry.TileCenter(state.Board.Map.Values[a.TargetTileIndex])),
                    },
                    _ => null
                };
                if (placement != null) placements.Add(placement);
            }

            // A settlement or city spot, a road's edge with the points it is drawn with; setup placements are always clickable
            JsonObject Spot(string kind, int index, bool setup) => new()
            {
                ["kind"] = kind,
                ["index"] = index,
                ["setup"] = setup,
                ["center"] = Point(geometry.IntersectionCenter(state.Board.Intersections[index])),
            };
            JsonObject Edge(int index, bool setup)
            {
                var p = geometry.RoadPoints(state.Board.Edges[index]);
                return new JsonObject
                {
                    ["kind"] = "road",
                    ["index"] = index,
                    ["setup"] = setup,
                    ["left"] = Point(p.left),
                    ["right"] = Point(p.right),
                    ["leftInset"] = Point(p.leftInset),
                    ["rightInset"] = Point(p.rightInset),
                    ["leftOutset"] = Point(p.leftOutset),
                    ["rightOutset"] = Point(p.rightOutset),
                };
            }

            JsonArray trades = [];
            foreach (Action action in legal)
            {
                if (TradeOf(action) is (ResourceCardType give, ResourceCardType get, int ratio))
                    trades.Add(new JsonObject { ["give"] = Name(give), ["get"] = Name(get), ["ratio"] = ratio });
            }

            JsonArray monopoly = [.. legal.OfType<MonopolyAction>().Select(a => (JsonNode)Name(a.ChosenType)).Distinct()];
            return new JsonObject
            {
                ["placements"] = placements,
                ["trades"] = trades,
                ["roll"] = legal.Any(a => a is RollAction),
                ["end"] = legal.Any(a => a is EndTurnAction),
                ["buy"] = legal.Any(a => a is BuyDevelopmentCardAction),
                ["knight"] = legal.Any(a => a is KnightAction),
                ["roadBuilding"] = legal.Any(a => a is RoadBuildingAction),
                // The pairs Year of Plenty may take (the second null where the bank holds a single card)
                ["plenty"] = new JsonArray([.. legal.OfType<YearOfPlentyAction>().Select(a => (JsonNode)new JsonArray(Name(a.FirstChoice), a.SecondChoice is ResourceCardType second ? Name(second) : null))]),
                ["monopoly"] = monopoly,
                ["discard"] = legal.Any(a => a is DiscardAction) ? state.Players[player].ResourceCards.Count() / 2 : 0,
                ["respond"] = legal.Any(a => a is RespondToTradeAction),
                // Accepting needs the asked cards: without them only the rejection is legal
                ["accept"] = legal.Any(a => a is RespondToTradeAction { Accept: true }),
                // Trading with players (GameScreen.Trade): whether the player may offer now, how many offers are left this turn
                // and to whom; once everyone answered, whom the offerer may trade with and whether it may withdraw
                ["offer"] = OfferTradeAction.IsTurnValid(state, player) && state.Players[player].ResourceCards.Count() > 0
                    ? new JsonObject
                    {
                        ["left"] = state.Settings.TradeOfferLimit - state.Turn.TradeOffersThisTurn,
                        ["to"] = new JsonArray([.. Enumerable.Range(0, state.Players.Length).Where(p => p != player).Select(p => (JsonNode)p)]),
                    }
                    : null,
                ["confirm"] = new JsonArray([.. legal.OfType<ConfirmTradeAction>().Select(c => (JsonNode)(int)c.Partner)]),
                ["withdraw"] = legal.Any(a => a is CancelTradeAction),
                ["freeRoads"] = state.Players[player].BuildingStock.FreeRoads,
                ["hasPlayedDevelopment"] = state.Turn.HasPlayedDevelopmentCard,
            };
        }

        public static (ResourceCardType give, ResourceCardType get, int ratio)? TradeOf(Action action) => action switch
        {
            FourToOneTradeAction t => (t.InputType, t.OutputType, 4),
            ThreeToOneTradeAction t => (t.InputType, t.OutputType, 3),
            TwoToOneTradeAction t => (t.InputType, t.OutputType, 2),
            _ => null
        };

        // Cards by type as the page sends them ({"Lumber": 2, ...}, missing types none); null for anything else
        private static CardSet<ResourceCardType>? Cards(JsonNode? node)
        {
            if (node is not JsonObject json) return null;
            CardSet<ResourceCardType> cards = new();
            foreach (ResourceCardType type in CardTypeExtensions.ResourceTypes)
            {
                int count = (int?)json[type.ToString()] ?? 0;
                if (count < 0 || count > 19) return null;
                cards.Add(type, (uint)count);
            }
            return cards;
        }

        private static ResourceCardType Resource(JsonNode? node) =>
            Enum.TryParse((string?)node, out ResourceCardType type) && type != ResourceCardType.Unknown && Enum.IsDefined(type)
                ? type : throw new FormatException($"\"{node}\" is not a resource");

        /// <summary>
        /// The legal move a description names for a player, or null if it names none now
        /// </summary>
        public static Action? Find(GameState state, int player, JsonNode move)
        {
            if (state.HasEnded) return null;
            // Read as the text it is sent as, so numbers of any type in a node built in memory compare as a page's do
            move = JsonNode.Parse(move.ToJsonString())!;
            List<Action> legal = LegalActionProvider.GetActionsForState(state, (sbyte)player);
            int? index = (int?)move["index"];
            switch ((string?)move["kind"])
            {
                case "roll": return legal.FirstOrDefault(a => a is RollAction);
                case "end": return legal.FirstOrDefault(a => a is EndTurnAction);
                case "buy": return legal.FirstOrDefault(a => a is BuyDevelopmentCardAction);
                case "knight": return legal.FirstOrDefault(a => a is KnightAction);
                case "roadBuilding": return legal.FirstOrDefault(a => a is RoadBuildingAction);
                case "settlement":
                    return legal.FirstOrDefault(a => a switch
                    {
                        FirstInitialSettlementAction s => s.IntersectionIndex == index,
                        SecondInitialSettlementAction s => s.IntersectionIndex == index,
                        SettlementAction s => s.IntersectionIndex == index,
                        _ => false
                    });
                case "city": return legal.FirstOrDefault(a => a is CityAction c && c.IntersectionIndex == index);
                case "road":
                    return legal.FirstOrDefault(a => a switch
                    {
                        FirstInitialRoadAction r => r.EdgeIndex == index,
                        SecondInitialRoadAction r => r.EdgeIndex == index,
                        RoadAction r => r.EdgeIndex == index,
                        _ => false
                    });
                case "robber":
                    {
                        int? victim = (int?)move["victim"];
                        return legal.FirstOrDefault(a => a is RobberAction r && r.TargetTileIndex == index && r.TargetPlayerIndex == victim);
                    }
                case "trade":
                    {
                        ResourceCardType give = Resource(move["give"]), get = Resource(move["get"]);
                        // The best rate the player has for the pair
                        return legal.Where(a => TradeOf(a) is var t && t?.give == give && t?.get == get).OrderBy(a => TradeOf(a)!.Value.ratio).FirstOrDefault();
                    }
                case "plenty":
                    {
                        ResourceCardType first = Resource(move["first"]);
                        ResourceCardType? second = move["second"] is JsonNode s ? Resource(s) : null;
                        return legal.FirstOrDefault(a => a is YearOfPlentyAction p
                            && (p.FirstChoice == first && p.SecondChoice == second || second is ResourceCardType other && p.FirstChoice == other && p.SecondChoice == first));
                    }
                case "monopoly":
                    {
                        ResourceCardType type = Resource(move["type"]);
                        return legal.FirstOrDefault(a => a is MonopolyAction m && m.ChosenType == type);
                    }
                case "respond":
                    {
                        bool accept = (bool?)move["accept"] ?? false;
                        return legal.FirstOrDefault(a => a is RespondToTradeAction r && r.Accept == accept);
                    }
                case "offer":
                    {
                        if (Cards(move["give"]) is not { } give || Cards(move["get"]) is not { } get || move["to"] is not JsonArray to) return null;
                        byte recipients = 0;
                        foreach (JsonNode? seat in to)
                        {
                            if ((int?)seat is not int s || s < 0 || s >= state.Players.Length) return null;
                            recipients |= (byte)(1 << s);
                        }
                        OfferTradeAction offer = new((sbyte)player, give, get, recipients);
                        return offer.IsValidFor(state) ? offer : null;
                    }
                case "counter":
                    {
                        // From the answering player's side, what it gives and gets; the action takes the offerer's terms
                        if (Cards(move["give"]) is not { } give || Cards(move["get"]) is not { } get) return null;
                        CounterTradeAction counter = new((sbyte)player, get, give);
                        return counter.IsValidFor(state) ? counter : null;
                    }
                case "confirm":
                    {
                        int? partner = (int?)move["partner"];
                        return legal.FirstOrDefault(a => a is ConfirmTradeAction c && c.Partner == partner);
                    }
                case "withdraw":
                    return legal.FirstOrDefault(a => a is CancelTradeAction);
                case "discard":
                    {
                        if (!legal.Any(a => a is DiscardAction)) return null;
                        CardSet<ResourceCardType> cards = new();
                        foreach (ResourceCardType type in CardTypeExtensions.ResourceTypes)
                        {
                            int count = (int?)move["cards"]?[type.ToString()] ?? 0;
                            if (count < 0 || count > 19) return null;
                            cards.Add(type, (uint)count);
                        }
                        DiscardAction discard = new((sbyte)player, cards);
                        return discard.IsValidFor(state) ? discard : null;
                    }
                default:
                    return null;
            }
        }
    }
}
