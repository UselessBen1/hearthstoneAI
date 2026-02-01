using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using HearthDb.Enums;
using Hearthstone_Deck_Tracker.API;
using Hearthstone_Deck_Tracker.Enums;
using Hearthstone_Deck_Tracker.Hearthstone;
using Hearthstone_Deck_Tracker.Hearthstone.Entities;
using Hearthstone_Deck_Tracker.Live.Data;
using Hearthstone_Deck_Tracker.Utility.Logging;
using Newtonsoft.Json;
using BoardDamageCard = Hearthstone_Deck_Tracker.Utility.BoardDamage.BoardCard;

namespace Hearthstone_Deck_Tracker.Live
{
	internal static class GameStatusSnapshotManager
	{
		private static readonly BoardStateWatcher BoardStateWatcher = CreateBoardStateWatcher();
		private static readonly string SnapshotPath = Path.Combine(Config.Instance.DataDir, "game_status.json");
		private static readonly string ReadableSnapshotPath = Path.Combine(Config.Instance.DataDir, "game_status_readable.json");
		private static BoardState? _lastSnapshot;
		private static BoardState? _latestBoardState;
		private static bool _running;
		private static readonly Dictionary<int, ReadableCardInfo> CardInfoCache = new();
		private static readonly List<ReadableAction> ActionLog = new();
		private static readonly object ActionLock = new();
		private const int MaxActions = 200;
		private static int _actionSequence;
		private static int _lastActionSequenceSnapshot;
		private static int? _lastPlayerManaSnapshot;
		private static int? _lastPlayerManaAction;
		private static ActivePlayer? _lastTurnStartPlayer;
		private static bool _handlersRegistered;

		public static void Start()
		{
			if(_running)
				return;
			_running = true;
			_lastSnapshot = null;
			_latestBoardState = null;
			_lastPlayerManaSnapshot = null;
			_lastPlayerManaAction = null;
			_lastTurnStartPlayer = null;
			ClearActionLog();
			OllamaLiveClient.Reset();
			EnsureHandlersRegistered();
			BoardStateWatcher.Start();
		}

		public static void Stop()
		{
			if(!_running)
				return;
			_running = false;
			BoardStateWatcher.Stop();
			_lastSnapshot = null;
			_latestBoardState = null;
			_lastPlayerManaSnapshot = null;
			_lastPlayerManaAction = null;
			_lastTurnStartPlayer = null;
			OllamaLiveClient.Reset();
		}

		private static BoardStateWatcher CreateBoardStateWatcher()
		{
			var watcher = new BoardStateWatcher();
			watcher.OnNewBoardState += OnNewBoardState;
			return watcher;
		}

		private static void EnsureHandlersRegistered()
		{
			if(_handlersRegistered)
				return;
			_handlersRegistered = true;

			GameEvents.OnGameStart.Add(() => LogAction("game_start", "game", null));
			GameEvents.OnGameEnd.Add(() => LogAction("game_end", "game", null));
			GameEvents.OnTurnStart.Add(player =>
			{
				var previousTurn = _lastTurnStartPlayer;
				_lastTurnStartPlayer = player;
				if(previousTurn == ActivePlayer.Player && player == ActivePlayer.Opponent)
					LogAction("end_turn", "player", null);

				LogAction("turn_start", player == ActivePlayer.Player ? "player" : "opponent", null);
				if(player == ActivePlayer.Player)
				{
					_lastPlayerManaAction = GetPlayerManaCurrent(Core.Game?.PlayerEntity);
					EmitTurnSnapshot();
				}
			});

			GameEvents.OnPlayerPlay.Add(card => LogAction("play", "player", card));
			GameEvents.OnOpponentPlay.Add(card => LogAction("play", "opponent", card));

			GameEvents.OnPlayerDraw.Add(card => LogAction("draw", "player", card));
			GameEvents.OnOpponentDraw.Add(() => LogAction("draw", "opponent", null));

			GameEvents.OnPlayerGet.Add(card => LogAction("get", "player", card));
			GameEvents.OnOpponentGet.Add(() => LogAction("get", "opponent", null));

			GameEvents.OnPlayerMulligan.Add(card => LogAction("mulligan", "player", card));
			GameEvents.OnOpponentMulligan.Add(() => LogAction("mulligan", "opponent", null));

			GameEvents.OnPlayerHandDiscard.Add(card => LogAction("hand_discard", "player", card));
			GameEvents.OnOpponentHandDiscard.Add(card => LogAction("hand_discard", "opponent", card));

			GameEvents.OnPlayerDeckDiscard.Add(card => LogAction("deck_discard", "player", card));
			GameEvents.OnOpponentDeckDiscard.Add(card => LogAction("deck_discard", "opponent", card));

			GameEvents.OnPlayerPlayToDeck.Add(card => LogAction("play_to_deck", "player", card));
			GameEvents.OnOpponentPlayToDeck.Add(card => LogAction("play_to_deck", "opponent", card));

			GameEvents.OnPlayerPlayToHand.Add(card => LogAction("play_to_hand", "player", card));
			GameEvents.OnOpponentPlayToHand.Add(card => LogAction("play_to_hand", "opponent", card));

			GameEvents.OnPlayerPlayToGraveyard.Add(card => LogAction("play_to_graveyard", "player", card));
			GameEvents.OnOpponentPlayToGraveyard.Add(card => LogAction("play_to_graveyard", "opponent", card));

			GameEvents.OnPlayerCreateInDeck.Add(card => LogAction("create_in_deck", "player", card));
			GameEvents.OnOpponentCreateInDeck.Add(card => LogAction("create_in_deck", "opponent", card));

			GameEvents.OnPlayerCreateInPlay.Add(card => LogAction("create_in_play", "player", card));
			GameEvents.OnOpponentCreateInPlay.Add(card => LogAction("create_in_play", "opponent", card));

			GameEvents.OnPlayerJoustReveal.Add(card => LogAction("joust_reveal", "player", card));
			GameEvents.OnOpponentJoustReveal.Add(card => LogAction("joust_reveal", "opponent", card));

			GameEvents.OnPlayerDeckToPlay.Add(card => LogAction("deck_to_play", "player", card));
			GameEvents.OnOpponentDeckToPlay.Add(card => LogAction("deck_to_play", "opponent", card));

			GameEvents.OnOpponentSecretTriggered.Add(card => LogAction("secret_triggered", "opponent", card));

			GameEvents.OnPlayerHeroPower.Add(() => LogHeroPowerAction("player"));
			GameEvents.OnOpponentHeroPower.Add(() => LogHeroPowerAction("opponent"));

			GameEvents.OnPlayerMinionAttack.Add(info => LogAttackAction("player", info));
			GameEvents.OnOpponentMinionAttack.Add(info => LogAttackAction("opponent", info));
			GameEvents.OnPlayerChoiceOptions.Add(info => LogChoiceOptions(info));
			GameEvents.OnPlayerChoiceChosen.Add(info => LogChoiceChosen(info));
		}

		private static void OnNewBoardState(BoardState boardState)
		{
			_latestBoardState = boardState;
		}

		private static void EmitTurnSnapshot()
		{
			var boardState = _latestBoardState;
			if(boardState == null)
				return;

			var previousSnapshot = _lastSnapshot;
			_lastSnapshot = boardState;

			try
			{
				var currentPlayerMana = GetPlayerManaCurrent(Core.Game?.PlayerEntity);
				var playerManaDelta = currentPlayerMana.HasValue && _lastPlayerManaSnapshot.HasValue
					? currentPlayerMana.Value - _lastPlayerManaSnapshot.Value
					: (int?)null;
				_lastPlayerManaSnapshot = currentPlayerMana;

				var payload = PayloadFactory.BoardState(boardState);
				var json = JsonConvert.SerializeObject(payload);
				WriteSnapshot(SnapshotPath, json);
				var shouldBuildReadablePayload = (Config.Instance.OllamaLiveEnabled && Config.Instance.OllamaSendBoardState)
					|| Config.Instance.ConsoleGameStatusLogging;
#if DEBUG
				shouldBuildReadablePayload = true;
#endif
				if(shouldBuildReadablePayload)
				{
					var readablePayload = BuildReadablePayload(boardState, previousSnapshot, playerManaDelta);
					if(Config.Instance.OllamaLiveEnabled && Config.Instance.OllamaSendBoardState)
						OllamaLiveClient.EnqueueBoardState(readablePayload);
					var shouldWriteConsole = Config.Instance.ConsoleGameStatusLogging;
#if DEBUG
					shouldWriteConsole = true;
#endif
					var shouldSerializeReadableJson = shouldWriteConsole;
#if DEBUG
					shouldSerializeReadableJson = true;
#endif
					if(shouldSerializeReadableJson)
					{
						var readableJson = JsonConvert.SerializeObject(
							readablePayload,
							Formatting.Indented,
							new JsonSerializerSettings { NullValueHandling = NullValueHandling.Ignore }
						);
						if(shouldWriteConsole)
							WriteConsoleSnapshot(readableJson);
#if DEBUG
						WriteSnapshot(ReadableSnapshotPath, readableJson);
#endif
					}
				}
			}
			catch(Exception ex)
			{
				Log.Error(ex);
			}
		}

		private static void WriteSnapshot(string path, string json)
		{
			try
			{
				var directory = Path.GetDirectoryName(path);
				if(!string.IsNullOrEmpty(directory))
					Directory.CreateDirectory(directory);

				var tempPath = path + ".tmp";
				File.WriteAllText(tempPath, json);
				File.Copy(tempPath, path, true);
				File.Delete(tempPath);
			}
			catch(Exception ex)
			{
				Log.Error(ex);
			}
		}

		private static void WriteConsoleSnapshot(string json)
		{
			try
			{
				Console.WriteLine(json);
				Debug.WriteLine(json);
			}
			catch(Exception ex)
			{
				Log.Error(ex);
			}
		}

		private static Dictionary<string, object?> BuildReadablePayload(
			BoardState boardState,
			BoardState? previousSnapshot,
			int? playerManaDelta
		)
		{
			var actions = BuildReadableActions();
			var actionsSinceLast = BuildActionsSinceLast(actions);
			return new Dictionary<string, object?>
			{
				["type"] = "board_state",
				["version"] = 3,
				["data"] = BuildReadableBoardState(boardState, previousSnapshot, actions, actionsSinceLast, playerManaDelta)
			};
		}

		private static Dictionary<string, object?> BuildReadableBoardState(
			BoardState boardState,
			BoardState? previousSnapshot,
			List<ReadableAction> actions,
			List<ReadableAction> actionsSinceLast,
			int? playerManaDelta
		)
		{
			var game = Core.Game;
			return new Dictionary<string, object?>
			{
				["player"] = BuildReadablePlayer(boardState.Player, game?.Player, game?.PlayerEntity, includeMana: true),
				["opponent"] = BuildReadablePlayer(boardState.Opponent, game?.Opponent, game?.OpponentEntity, includeMana: false),
				["game_type"] = boardState.GameType.ToString(),
				["turn"] = BuildTurnInfo(),
				["turn_owner"] = game?.PlayerEntity?.IsCurrentPlayer ?? false ? "you" : "opponent",
				["turn_marker"] = game?.PlayerEntity?.IsCurrentPlayer ?? false ? "YOUR_TURN" : "OPPONENT_TURN",
				["turn_start"] = IsYourTurnStart(actionsSinceLast),
				["changes"] = BuildReadableChanges(previousSnapshot, boardState, playerManaDelta),
				["legal_actions"] = BuildLegalActions(),
				["actions"] = actions,
				["actions_since_last"] = actionsSinceLast,
				["traditional_anomaly"] = boardState.TraditionalAnomaly.HasValue ? ToCardInfo(boardState.TraditionalAnomaly.Value) : null,
				["battlegrounds_anomaly"] = boardState.BattlegroundsAnomaly.HasValue ? ToCardInfo(boardState.BattlegroundsAnomaly.Value) : null,
				["bobs_buddy_state"] = boardState.BobsBuddyOutput
			};
		}

		private static Dictionary<string, object?>? BuildReadablePlayer(
			BoardStatePlayer? player,
			Player? gamePlayer,
			Entity? playerEntity,
			bool includeMana
		)
		{
			if(player == null)
				return null;
			var heroPowerInfo = ToCardInfo(player.HeroPower);
			var output = new Dictionary<string, object?>
			{
				["board"] = ToCardInfos(player.Board),
				["hand"] = BuildReadableHand(player.Hand),
				["deck"] = BuildReadableDeck(player.Deck),
				["hero"] = ToCardInfo(player.Hero),
				["hero_power"] = heroPowerInfo,
				["hero_spell"] = heroPowerInfo,
				["weapon"] = ToCardInfo(player.Weapon),
				["hero_attack"] = GetHeroAttack(gamePlayer, playerEntity),
				["hero_health"] = GetHeroHealth(gamePlayer, playerEntity),
				["hero_armor"] = GetHeroArmor(gamePlayer, playerEntity),
				["first_trinket"] = player.FirstTrinket.HasValue ? ToCardInfo(player.FirstTrinket.Value) : null,
				["second_trinket"] = player.SecondTrinket.HasValue ? ToCardInfo(player.SecondTrinket.Value) : null,
				["fatigue"] = player.Fatigue,
				["secrets"] = ToCardInfos(player.Secrets),
				["quest"] = BuildReadableQuest(player.Quest)
			};
			if(includeMana)
				output["mana"] = BuildManaInfo(playerEntity);
			return output;
		}

		private static Dictionary<string, object?>? BuildReadableHand(BoardStateHand? hand)
		{
			if(hand == null)
				return null;
			return new Dictionary<string, object?>
			{
				["size"] = hand.Size,
				["cards"] = ToCardInfos(hand.Cards)
			};
		}

		private static Dictionary<string, object?>? BuildReadableDeck(BoardStateDeck? deck)
		{
			if(deck == null)
				return null;
			return new Dictionary<string, object?>
			{
				["cards"] = BuildReadableDeckCards(deck.Cards),
				["sideboards"] = BuildReadableSideboards(deck.Sideboards),
				["name"] = deck.Name,
				["hero"] = ToCardInfo(deck.Hero),
				["format"] = deck.Format.ToString(),
				["wins"] = deck.Wins,
				["losses"] = deck.Losses,
				["size"] = deck.Size
			};
		}

		private static Dictionary<string, object?>? BuildReadableQuest(BoardStateQuest? quest)
		{
			if(quest == null)
				return null;
			return new Dictionary<string, object?>
			{
				["card"] = ToCardInfo(quest.DbfId),
				["progress"] = quest.Progress,
				["total"] = quest.Total
			};
		}

		private static Dictionary<string, object?>? BuildManaInfo(Entity? playerEntity)
		{
			if(playerEntity == null)
				return null;
			var max = playerEntity.GetTag(GameTag.RESOURCES);
			var used = playerEntity.GetTag(GameTag.RESOURCES_USED);
			var temp = playerEntity.GetTag(GameTag.TEMP_RESOURCES);
			var available = GetPlayerManaCurrent(playerEntity) ?? 0;
			var overloadOwed = playerEntity.GetTag(GameTag.OVERLOAD_OWED);
			var overloadLocked = playerEntity.GetTag(GameTag.OVERLOAD_LOCKED);
			return new Dictionary<string, object?>
			{
				["current"] = available,
				["max"] = max,
				["temp"] = temp,
				["used"] = used,
				["overload_owed"] = overloadOwed,
				["overload_locked"] = overloadLocked
			};
		}

		private static int GetHeroAttack(Player? gamePlayer, Entity? playerEntity)
		{
			return GetHeroEntity(gamePlayer, playerEntity)?.GetTag(GameTag.ATK) ?? 0;
		}

		private static int GetHeroHealth(Player? gamePlayer, Entity? playerEntity)
		{
			return GetHeroEntity(gamePlayer, playerEntity)?.Health ?? 0;
		}

		private static int GetHeroArmor(Player? gamePlayer, Entity? playerEntity)
		{
			return GetHeroEntity(gamePlayer, playerEntity)?.GetTag(GameTag.ARMOR) ?? 0;
		}

		private static Entity? GetHeroEntity(Player? gamePlayer, Entity? playerEntity)
		{
			var heroEntity = gamePlayer?.Hero;
			if(heroEntity == null && playerEntity != null)
			{
				var heroEntityId = playerEntity.GetTag(GameTag.HERO_ENTITY);
				if(Core.Game?.Entities.TryGetValue(heroEntityId, out var entity) == true)
					heroEntity = entity;
			}
			return heroEntity;
		}

		private static int? GetPlayerManaCurrent(Entity? playerEntity)
		{
			if(playerEntity == null)
				return null;
			var max = playerEntity.GetTag(GameTag.RESOURCES);
			var used = playerEntity.GetTag(GameTag.RESOURCES_USED);
			var temp = playerEntity.GetTag(GameTag.TEMP_RESOURCES);
			return Math.Max(0, max + temp - used);
		}

		private static Dictionary<string, object?>? BuildLegalActions()
		{
			var game = Core.Game;
			if(game == null)
				return null;
			var isPlayerTurn = game.PlayerEntity?.IsCurrentPlayer ?? false;
			var currentMana = GetPlayerManaCurrent(game.PlayerEntity) ?? 0;

			var output = new Dictionary<string, object?>
			{
				["is_player_turn"] = isPlayerTurn,
				["turn_owner"] = isPlayerTurn ? "you" : "opponent",
				["turn_phase"] = isPlayerTurn ? "your_turn" : "opponent_turn",
				["player_mana_current"] = currentMana
			};

			var boardSlotsUsed = game.Player?.Board.Count(x => x.TakesBoardSlot) ?? 0;
			const int boardSlotsMax = 7;
			output["board_slots_used"] = boardSlotsUsed;
			output["board_slots_max"] = boardSlotsMax;

			if(!isPlayerTurn)
			{
				var playCards = new List<Dictionary<string, object?>>();
				var heroPower = BuildHeroPowerAction(game, currentMana, isPlayerTurn);
				var attacks = new List<Dictionary<string, object?>>();
				output["play_cards"] = playCards;
				output["hero_power"] = heroPower;
				output["attacks"] = attacks;
				output["can_end_turn"] = false;
				var actionMenu = BuildActionMenu(playCards, heroPower, attacks, canEndTurn: false, isPlayerTurn: false, currentMana: currentMana);
				output["action_menu"] = actionMenu;
				output["action_menu_text"] = BuildActionMenuText(actionMenu);
				return output;
			}

			var playableCards = BuildPlayableCards(game, currentMana, boardSlotsUsed < boardSlotsMax);
			var heroPowerAction = BuildHeroPowerAction(game, currentMana, isPlayerTurn);
			var attackActions = BuildAttackActions(game, isPlayerTurn);
			output["play_cards"] = playableCards;
			output["hero_power"] = heroPowerAction;
			output["attacks"] = attackActions;
			output["can_end_turn"] = true;
			var actionMenuActive = BuildActionMenu(playableCards, heroPowerAction, attackActions, canEndTurn: true, isPlayerTurn: true, currentMana: currentMana);
			output["action_menu"] = actionMenuActive;
			output["action_menu_text"] = BuildActionMenuText(actionMenuActive);

			return output;
		}

		private static List<Dictionary<string, object?>> BuildPlayableCards(GameV2 game, int currentMana, bool hasBoardSpace)
		{
			var output = new List<Dictionary<string, object?>>();
			var player = game.Player;
			if(player == null)
				return output;
			foreach(var entity in player.Hand)
			{
				if(!entity.IsPlayableCard)
					continue;
				if(!entity.HasCardId && string.IsNullOrEmpty(entity.Name))
					continue;
				if(!IsEntityPlayableNow(entity, currentMana, hasBoardSpace))
					continue;
				var cost = GetEffectiveHandCost(entity);
				output.Add(new Dictionary<string, object?>
				{
					["action"] = "PLAY_CARD",
					["card"] = GetEntityName(entity),
					["cost"] = cost,
					["entity_id"] = entity.Id
				});
				var targetsInfo = BuildTargetingInfo(entity, game, isHeroPower: false);
				if(targetsInfo != null)
				{
					var last = output[output.Count - 1];
					last["requires_target"] = targetsInfo.RequiresTarget;
					last["targets"] = targetsInfo.Targets;
				}
			}
			return output;
		}

		private static Dictionary<string, object?> BuildHeroPowerAction(GameV2 game, int currentMana, bool isPlayerTurn)
		{
			var player = game.Player;
			var heroPowerEntity = GetCurrentHeroPowerEntity(player);
			if(heroPowerEntity == null)
			{
				return new Dictionary<string, object?>
				{
					["action"] = "HERO_POWER",
					["available"] = false
				};
			}

			var cost = heroPowerEntity.Cost;
			var available = isPlayerTurn
				&& cost <= currentMana
				&& !IsHeroPowerExhausted(heroPowerEntity)
				&& IsEntityPlayableTagAllowed(heroPowerEntity);
			var output = new Dictionary<string, object?>
			{
				["action"] = "HERO_POWER",
				["name"] = GetEntityName(heroPowerEntity),
				["cost"] = cost,
				["available"] = available
			};
			var targetsInfo = BuildTargetingInfo(heroPowerEntity, game, isHeroPower: true);
			if(targetsInfo != null)
			{
				output["requires_target"] = targetsInfo.RequiresTarget;
				output["targets"] = targetsInfo.Targets;
			}
			return output;
		}

		private static List<Dictionary<string, object?>> BuildAttackActions(GameV2 game, bool isPlayerTurn)
		{
			var output = new List<Dictionary<string, object?>>();
			if(game.Player == null)
				return output;

			var targets = BuildAttackTargets(game);
			foreach(var entity in game.Player.Board.Where(x => x.IsMinion || x.IsHero))
			{
				var boardCard = new BoardDamageCard(entity, isPlayerTurn);
				if(!boardCard.Include || boardCard.Attack <= 0)
					continue;
				output.Add(new Dictionary<string, object?>
				{
					["action"] = "ATTACK",
					["attacker"] = GetEntityName(entity),
					["entity_id"] = entity.Id,
					["attack"] = boardCard.Attack,
					["targets"] = targets
				});
			}
			return output;
		}

		private static List<Dictionary<string, object?>> BuildAttackTargets(GameV2 game)
		{
			var output = new List<Dictionary<string, object?>>();
			if(game.Opponent == null)
				return output;

			var opponentMinions = game.Opponent.Board.Where(x => x.IsMinion).ToList();
			var taunts = opponentMinions.Where(x => x.GetTag(GameTag.TAUNT) == 1).ToList();
			var targetMinions = taunts.Any() ? taunts : opponentMinions;

			foreach(var entity in targetMinions)
				output.Add(BuildTargetEntry(entity, isHero: false, isTaunt: entity.GetTag(GameTag.TAUNT) == 1));

			var hero = game.Opponent.Hero;
			if(hero != null && !taunts.Any())
				output.Add(BuildTargetEntry(hero, isHero: true, isTaunt: false));

			return output;
		}

		private static Dictionary<string, object?> BuildTargetEntry(Entity entity, bool isHero, bool isTaunt)
		{
			return new Dictionary<string, object?>
			{
				["name"] = GetEntityName(entity),
				["entity_id"] = entity.Id,
				["type"] = isHero ? "hero" : "minion",
				["taunt"] = isTaunt
			};
		}

		private static Entity? GetCurrentHeroPowerEntity(Player? player)
		{
			if(player == null)
				return null;
			return player.PlayerEntities.FirstOrDefault(x => x.IsHeroPower && x.IsInPlay);
		}

		private static bool IsHeroPowerExhausted(Entity heroPowerEntity)
		{
			return heroPowerEntity.GetTag(GameTag.EXHAUSTED) == 1
				|| heroPowerEntity.GetTag(GameTag.BACON_HERO_POWER_ACTIVATED) == 1;
		}

		private static bool IsEntityPlayableNow(Entity entity, int currentMana, bool hasBoardSpace)
		{
			if(!IsEntityPlayableTagAllowed(entity))
				return false;
			var cost = GetEffectiveHandCost(entity);
			if(cost > currentMana)
				return false;
			if(entity.TakesBoardSlot && !hasBoardSpace)
				return false;
			return true;
		}

		private static int GetEffectiveHandCost(Entity entity)
		{
			// Prefer last-known cost in hand for dynamic cost changes.
			var handCost = entity.GetTag(GameTag.TAG_LAST_KNOWN_COST_IN_HAND);
			if(handCost > 0)
				return handCost;
			return entity.Cost;
		}

		private static bool IsEntityPlayableTagAllowed(Entity entity)
		{
			if(entity.GetTag(GameTag.CANT_PLAY) > 0)
				return false;
			if(entity.GetTag(GameTag.LITERALLY_UNPLAYABLE) > 0)
				return false;
			return true;
		}

		private sealed class TargetingInfo
		{
			public bool RequiresTarget { get; init; }
			public List<Dictionary<string, object?>> Targets { get; init; } = new();
		}

		private sealed class TargetingRule
		{
			public bool AllowFriendly { get; init; }
			public bool AllowEnemy { get; init; }
			public bool AllowMinion { get; init; }
			public bool AllowHero { get; init; }
			public bool AllowCharacter { get; init; }
			public bool DamagedOnly { get; init; }
			public bool UndamagedOnly { get; init; }
			public HearthDb.Enums.Race? RequiredRace { get; init; }
			public bool RequiresTarget { get; init; }
		}

		private static TargetingInfo? BuildTargetingInfo(Entity sourceEntity, GameV2 game, bool isHeroPower)
		{
			var card = Database.GetCardFromId(sourceEntity.CardId);
			var text = card?.EnglishText ?? string.Empty;
			if(!TryInferTargetingRule(text, out var rule))
				return null;
			if(!rule.RequiresTarget)
				return null;
			var targets = BuildTargetsFromRule(rule, game, sourceEntity.IsSpell, isHeroPower);
			return new TargetingInfo
			{
				RequiresTarget = true,
				Targets = targets
			};
		}

		private static bool TryInferTargetingRule(string text, out TargetingRule rule)
		{
			rule = new TargetingRule();
			if(string.IsNullOrWhiteSpace(text))
				return false;
			var lower = text.ToLowerInvariant();

			var containsTarget = lower.Contains("target");
			var containsChoose = lower.Contains("choose a") || lower.Contains("choose an") || lower.Contains("choose any");
			var containsAll = lower.Contains("all ");
			var containsRandom = lower.Contains("random");

			var requiresTarget = containsTarget || containsChoose;
			if(!requiresTarget)
			{
				var hasSingleTargetPhrase = lower.Contains("a minion") || lower.Contains("an enemy") || lower.Contains("a character")
					|| lower.Contains("a hero") || lower.Contains("a friendly") || lower.Contains("an ally");
				var hasSingleTargetEffect = lower.Contains("deal") || lower.Contains("restore") || lower.Contains("freeze")
					|| lower.Contains("silence") || lower.Contains("destroy") || lower.Contains("return") || lower.Contains("give");
				if(hasSingleTargetPhrase && hasSingleTargetEffect && !containsAll && !containsRandom)
					requiresTarget = true;
				if(!requiresTarget && hasSingleTargetPhrase && !containsAll && !containsRandom)
					requiresTarget = true;
			}

			if(!requiresTarget)
				return false;

			var friendly = lower.Contains("friendly minion") || lower.Contains("friendly character") || lower.Contains("friendly hero")
				|| lower.Contains("your minion") || lower.Contains("your character") || lower.Contains("your hero");
			var enemy = lower.Contains("enemy");
			if(!friendly && !enemy)
			{
				friendly = true;
				enemy = true;
			}

			var allowMinion = lower.Contains("minion");
			var allowHero = lower.Contains("hero");
			var allowCharacter = lower.Contains("character");
			if(!allowMinion && !allowHero && !allowCharacter)
				allowCharacter = true;

			var damagedOnly = lower.Contains("damaged");
			var undamagedOnly = lower.Contains("undamaged");
			if(damagedOnly && undamagedOnly)
				undamagedOnly = false;

			var requiredRace = TryGetRequiredRace(lower);

			rule = new TargetingRule
			{
				AllowFriendly = friendly,
				AllowEnemy = enemy,
				AllowMinion = allowMinion,
				AllowHero = allowHero,
				AllowCharacter = allowCharacter,
				DamagedOnly = damagedOnly,
				UndamagedOnly = undamagedOnly,
				RequiredRace = requiredRace,
				RequiresTarget = true
			};
			return true;
		}

		private static HearthDb.Enums.Race? TryGetRequiredRace(string lower)
		{
			if(lower.Contains("beast"))
				return HearthDb.Enums.Race.BEAST;
			if(lower.Contains("dragon"))
				return HearthDb.Enums.Race.DRAGON;
			if(lower.Contains("demon"))
				return HearthDb.Enums.Race.DEMON;
			if(lower.Contains("mech"))
				return HearthDb.Enums.Race.MECHANICAL;
			if(lower.Contains("murloc"))
				return HearthDb.Enums.Race.MURLOC;
			if(lower.Contains("elemental"))
				return HearthDb.Enums.Race.ELEMENTAL;
			if(lower.Contains("totem"))
				return HearthDb.Enums.Race.TOTEM;
			if(lower.Contains("pirate"))
				return HearthDb.Enums.Race.PIRATE;
			if(lower.Contains("naga"))
				return HearthDb.Enums.Race.NAGA;
			if(lower.Contains("undead"))
				return HearthDb.Enums.Race.UNDEAD;
			if(lower.Contains("quilboar"))
				return HearthDb.Enums.Race.QUILBOAR;
			return null;
		}

		private static List<Dictionary<string, object?>> BuildTargetsFromRule(
			TargetingRule rule,
			GameV2 game,
			bool isSpell,
			bool isHeroPower
		)
		{
			var output = new List<Dictionary<string, object?>>();
			var added = new HashSet<int>();
			if(rule.AllowFriendly)
				AddTargets(output, added, GetFriendlyTargets(game, rule), isEnemy: false, isSpell, isHeroPower, rule);
			if(rule.AllowEnemy)
				AddTargets(output, added, GetEnemyTargets(game, rule), isEnemy: true, isSpell, isHeroPower, rule);
			return output;
		}

		private static IEnumerable<Entity> GetFriendlyTargets(GameV2 game, TargetingRule rule)
		{
			var player = game.Player;
			if(player == null)
				return Enumerable.Empty<Entity>();
			return SelectEntitiesByType(player, player.Hero, rule);
		}

		private static IEnumerable<Entity> GetEnemyTargets(GameV2 game, TargetingRule rule)
		{
			var opponent = game.Opponent;
			if(opponent == null)
				return Enumerable.Empty<Entity>();
			return SelectEntitiesByType(opponent, opponent.Hero, rule);
		}

		private static IEnumerable<Entity> SelectEntitiesByType(Player player, Entity? hero, TargetingRule rule)
		{
			var entities = new List<Entity>();
			var wantsMinion = rule.AllowCharacter || rule.AllowMinion;
			var wantsHero = rule.AllowCharacter || rule.AllowHero;

			if(wantsMinion)
				entities.AddRange(player.Minions);
			if(wantsHero && hero != null)
				entities.Add(hero);
			return entities;
		}

		private static void AddTargets(
			List<Dictionary<string, object?>> output,
			HashSet<int> added,
			IEnumerable<Entity> candidates,
			bool isEnemy,
			bool isSpell,
			bool isHeroPower,
			TargetingRule rule
		)
		{
			foreach(var entity in candidates)
			{
				if(added.Contains(entity.Id))
					continue;
				if(!IsTargetable(entity, isEnemy, isSpell, isHeroPower))
					continue;
				if(rule.DamagedOnly && entity.GetTag(GameTag.DAMAGE) <= 0)
					continue;
				if(rule.UndamagedOnly && entity.GetTag(GameTag.DAMAGE) > 0)
					continue;
				if(rule.RequiredRace.HasValue && !EntityHasRace(entity, rule.RequiredRace.Value))
					continue;

				output.Add(BuildTargetEntry(entity, isHero: entity.IsHero, isTaunt: entity.GetTag(GameTag.TAUNT) == 1));
				added.Add(entity.Id);
			}
		}

		private static bool EntityHasRace(Entity entity, HearthDb.Enums.Race requiredRace)
		{
			var card = Database.GetCardFromId(entity.CardId);
			if(card != null && card.HasRace(requiredRace))
				return true;
			var raceTag = entity.GetTag(GameTag.CARDRACE);
			return raceTag == (int)requiredRace;
		}

		private static bool IsTargetable(Entity entity, bool isEnemy, bool isSpell, bool isHeroPower)
		{
			if(entity.GetTag(GameTag.CANT_BE_TARGETED) == 1)
				return false;
			if(isEnemy && entity.GetTag(GameTag.CANT_BE_TARGETED_BY_OPPONENTS) == 1)
				return false;
			if(entity.GetTag(GameTag.CANT_BE_TARGETED_BY_ABILITIES) == 1)
				return false;
			if(isSpell && entity.GetTag(GameTag.CANT_BE_TARGETED_BY_SPELLS) == 1)
				return false;
			if(isHeroPower && entity.GetTag(GameTag.CANT_BE_TARGETED_BY_HERO_POWERS) == 1)
				return false;
			if(isEnemy && entity.IsMinion && entity.GetTag(GameTag.STEALTH) == 1)
				return false;
			if(entity.GetTag(GameTag.DORMANT) == 1)
				return false;
			return true;
		}

		private static List<Dictionary<string, object?>> BuildActionMenu(
			List<Dictionary<string, object?>> playableCards,
			Dictionary<string, object?> heroPower,
			List<Dictionary<string, object?>> attacks,
			bool canEndTurn,
			bool isPlayerTurn,
			int currentMana
		)
		{
			var output = new List<Dictionary<string, object?>>();
			var actionId = 1;

			foreach(var cardAction in playableCards)
			{
				var cardName = GetString(cardAction, "card");
				var entityId = GetInt(cardAction, "entity_id");
				var requiresTarget = GetBool(cardAction, "requires_target");
				var targets = GetTargets(cardAction);
				var cost = GetInt(cardAction, "cost");
				if(requiresTarget && targets.Count > 0)
				{
					foreach(var target in targets)
					{
						AddAction(output, ref actionId, "PLAY_CARD", cardName, entityId, target, cost, currentMana);
					}
				}
				else if(!requiresTarget)
				{
					AddAction(output, ref actionId, "PLAY_CARD", cardName, entityId, null, cost, currentMana);
				}
			}

			var heroPowerAvailable = GetBool(heroPower, "available");
			if(heroPowerAvailable)
			{
				var heroPowerName = GetString(heroPower, "name");
				var requiresTarget = GetBool(heroPower, "requires_target");
				var targets = GetTargets(heroPower);
				var cost = GetInt(heroPower, "cost");
				if(requiresTarget && targets.Count > 0)
				{
					foreach(var target in targets)
					{
						AddAction(output, ref actionId, "HERO_POWER", heroPowerName, null, target, cost, currentMana);
					}
				}
				else if(!requiresTarget)
				{
					AddAction(output, ref actionId, "HERO_POWER", heroPowerName, null, null, cost, currentMana);
				}
			}

			foreach(var attack in attacks)
			{
				var attackerName = GetString(attack, "attacker");
				var attackerId = GetInt(attack, "entity_id");
				var targets = GetTargets(attack);
				foreach(var target in targets)
				{
					AddAction(output, ref actionId, "ATTACK", attackerName, attackerId, target, null, currentMana);
				}
			}

			if(canEndTurn)
				AddAction(output, ref actionId, "END_TURN", null, null, null, null, currentMana);

			if(!isPlayerTurn)
				AddAction(output, ref actionId, "WAIT", null, null, null, null, currentMana);

			return output;
		}

		private static void AddAction(
			List<Dictionary<string, object?>> output,
			ref int actionId,
			string actionType,
			string? actorName,
			int? actorEntityId,
			Dictionary<string, object?>? target,
			int? cost,
			int currentMana
		)
		{
			var entry = new Dictionary<string, object?>
			{
				["id"] = actionId++,
				["action"] = actionType
			};
			if(!string.IsNullOrEmpty(actorName))
				entry["name"] = actorName;
			if(actorEntityId.HasValue)
				entry["entity_id"] = actorEntityId.Value;
			if(target != null)
			{
				entry["target_id"] = GetInt(target, "entity_id");
				entry["target_name"] = GetString(target, "name");
				entry["target_type"] = GetString(target, "type");
			}
			if(cost.HasValue)
			{
				entry["cost"] = cost.Value;
				entry["mana_current"] = currentMana;
				entry["mana_ok"] = cost.Value <= currentMana;
			}
			entry["label"] = BuildActionLabel(actionType, actorName, target);
			output.Add(entry);
		}

		private static List<string> BuildActionMenuText(List<Dictionary<string, object?>> actionMenu)
		{
			var output = new List<string>();
			foreach(var entry in actionMenu)
			{
				var id = GetInt(entry, "id") ?? 0;
				var action = GetString(entry, "action") ?? "ACTION";
				var name = GetString(entry, "name") ?? "";
				var targetName = GetString(entry, "target_name") ?? "";
				var cost = GetInt(entry, "cost");
				var mana = GetInt(entry, "mana_current");
				var manaOk = GetBool(entry, "mana_ok");

				var label = action;
				if(!string.IsNullOrEmpty(name))
					label += $" {name}";
				if(!string.IsNullOrEmpty(targetName))
					label += $" -> {targetName}";
				if(cost.HasValue)
				{
					label += $" | cost={cost.Value}";
					if(mana.HasValue)
						label += $" mana={mana.Value}";
					label += $" mana_ok={manaOk.ToString().ToLowerInvariant()}";
				}

				output.Add($"{id}: {label}");
			}
			return output;
		}

		private static string BuildActionLabel(string actionType, string? actorName, Dictionary<string, object?>? target)
		{
			if(actionType == "END_TURN")
				return "END_TURN";
			if(actionType == "WAIT")
				return "WAIT";
			var name = string.IsNullOrEmpty(actorName) ? actionType : actorName!;
			if(target != null)
			{
				var targetName = GetString(target, "name");
				if(!string.IsNullOrEmpty(targetName))
					return $"{actionType}: {name} -> {targetName}";
			}
			return $"{actionType}: {name}";
		}

		private static List<Dictionary<string, object?>> GetTargets(Dictionary<string, object?> source)
		{
			if(!source.TryGetValue("targets", out var targetsObj))
				return new List<Dictionary<string, object?>>();
			return targetsObj as List<Dictionary<string, object?>> ?? new List<Dictionary<string, object?>>();
		}

		private static string? GetString(Dictionary<string, object?> source, string key)
		{
			return source.TryGetValue(key, out var value) ? value as string : null;
		}

		private static int? GetInt(Dictionary<string, object?> source, string key)
		{
			return source.TryGetValue(key, out var value) && value is int intValue ? intValue : (int?)null;
		}

		private static bool GetBool(Dictionary<string, object?> source, string key)
		{
			return source.TryGetValue(key, out var value) && value is bool boolValue && boolValue;
		}

		private static string GetEntityName(Entity entity)
		{
			if(!string.IsNullOrEmpty(entity.Name))
				return entity.Name!;
			if(!string.IsNullOrEmpty(entity.CardId))
			{
				var card = Database.GetCardFromId(entity.CardId);
				if(!string.IsNullOrEmpty(card?.LocalizedName))
					return card!.LocalizedName!;
				if(!string.IsNullOrEmpty(card?.Name))
					return card!.Name!;
			}
			return "Unknown";
		}

		private static Dictionary<string, object?>? BuildTurnInfo()
		{
			try
			{
				var game = Core.Game;
				if(game == null)
					return null;
				var activePlayer = "unknown";
				if(game.PlayerEntity?.IsCurrentPlayer ?? false)
					activePlayer = "player";
				else if(game.OpponentEntity?.IsCurrentPlayer ?? false)
					activePlayer = "opponent";

				return new Dictionary<string, object?>
				{
					["number"] = game.GetTurnNumber(),
					["active_player"] = activePlayer
				};
			}
			catch(Exception ex)
			{
				Log.Error(ex);
				return null;
			}
		}

		private static List<ReadableAction> BuildReadableActions()
		{
			lock(ActionLock)
			{
				return new List<ReadableAction>(ActionLog);
			}
		}

		private static List<ReadableAction> BuildActionsSinceLast(List<ReadableAction> actions)
		{
			var output = actions.FindAll(a => a.Sequence > _lastActionSequenceSnapshot);
			if(actions.Count > 0)
				_lastActionSequenceSnapshot = actions[actions.Count - 1].Sequence;
			return output;
		}

		private static bool IsYourTurnStart(List<ReadableAction> actionsSinceLast)
		{
			if(actionsSinceLast.Count == 0)
				return false;
			for(var i = actionsSinceLast.Count - 1; i >= 0; i--)
			{
				var action = actionsSinceLast[i];
				if(action.Action == "turn_start")
					return action.Actor == "player";
			}
			return false;
		}

		private static Dictionary<string, object?>? BuildReadableChanges(
			BoardState? previousSnapshot,
			BoardState currentSnapshot,
			int? playerManaDelta
		)
		{
			if(previousSnapshot == null)
				return null;

			var (playerBoardAdded, playerBoardRemoved) = DiffCards(previousSnapshot.Player?.Board, currentSnapshot.Player?.Board);
			var (opponentBoardAdded, opponentBoardRemoved) = DiffCards(previousSnapshot.Opponent?.Board, currentSnapshot.Opponent?.Board);
			var (playerHandAdded, playerHandRemoved) = DiffCards(previousSnapshot.Player?.Hand?.Cards, currentSnapshot.Player?.Hand?.Cards);
			var (playerSecretsAdded, playerSecretsRemoved) = DiffCards(previousSnapshot.Player?.Secrets, currentSnapshot.Player?.Secrets);
			var (opponentSecretsAdded, opponentSecretsRemoved) = DiffCards(previousSnapshot.Opponent?.Secrets, currentSnapshot.Opponent?.Secrets);

			var playerHandSizeDelta = GetSizeDelta(previousSnapshot.Player?.Hand?.Size, currentSnapshot.Player?.Hand?.Size);
			var opponentHandSizeDelta = GetSizeDelta(previousSnapshot.Opponent?.Hand?.Size, currentSnapshot.Opponent?.Hand?.Size);

			var output = new Dictionary<string, object?>
			{
				["player_board_added"] = playerBoardAdded,
				["player_board_removed"] = playerBoardRemoved,
				["opponent_board_added"] = opponentBoardAdded,
				["opponent_board_removed"] = opponentBoardRemoved,
				["player_hand_added"] = playerHandAdded,
				["player_hand_removed"] = playerHandRemoved,
				["player_hand_size_delta"] = playerHandSizeDelta,
				["opponent_hand_size_delta"] = opponentHandSizeDelta,
				["player_secrets_added"] = playerSecretsAdded,
				["player_secrets_removed"] = playerSecretsRemoved,
				["opponent_secrets_added"] = opponentSecretsAdded,
				["opponent_secrets_removed"] = opponentSecretsRemoved
			};
			if(playerManaDelta.HasValue && playerManaDelta.Value != 0)
				output["player_mana_delta"] = playerManaDelta.Value;
			return output;
		}

		private static int? GetSizeDelta(int? previousSize, int? currentSize)
		{
			if(!previousSize.HasValue || !currentSize.HasValue)
				return null;
			return currentSize.Value - previousSize.Value;
		}

		private static (List<ReadableCardChange> Added, List<ReadableCardChange> Removed) DiffCards(int[]? previous, int[]? current)
		{
			var previousCounts = CountCards(previous);
			var currentCounts = CountCards(current);
			var added = new List<ReadableCardChange>();
			var removed = new List<ReadableCardChange>();

			foreach(var kvp in currentCounts)
			{
				previousCounts.TryGetValue(kvp.Key, out var prevCount);
				var diff = kvp.Value - prevCount;
				if(diff > 0)
					added.Add(new ReadableCardChange(ToCardInfo(kvp.Key), diff));
			}

			foreach(var kvp in previousCounts)
			{
				currentCounts.TryGetValue(kvp.Key, out var currentCount);
				var diff = kvp.Value - currentCount;
				if(diff > 0)
					removed.Add(new ReadableCardChange(ToCardInfo(kvp.Key), diff));
			}

			return (added, removed);
		}

		private static Dictionary<int, int> CountCards(int[]? dbfIds)
		{
			var counts = new Dictionary<int, int>();
			if(dbfIds == null)
				return counts;
			foreach(var id in dbfIds)
			{
				if(id <= 0)
					continue;
				if(counts.TryGetValue(id, out var count))
					counts[id] = count + 1;
				else
					counts[id] = 1;
			}
			return counts;
		}

		private static List<Dictionary<string, object?>> BuildReadableDeckCards(List<int[]>? cards)
		{
			var output = new List<Dictionary<string, object?>>();
			if(cards == null)
				return output;
			foreach(var entry in cards)
			{
				if(entry.Length < 3)
					continue;
				output.Add(new Dictionary<string, object?>
				{
					["card"] = ToCardInfo(entry[0]),
					["count"] = entry[1],
					["in_deck"] = entry[2]
				});
			}
			return output;
		}

		private static List<Dictionary<string, object?>> BuildReadableSideboards(List<int[]>? sideboards)
		{
			var output = new List<Dictionary<string, object?>>();
			if(sideboards == null)
				return output;
			foreach(var entry in sideboards)
			{
				if(entry.Length < 4)
					continue;
				output.Add(new Dictionary<string, object?>
				{
					["owner"] = ToCardInfo(entry[0]),
					["card"] = ToCardInfo(entry[1]),
					["count"] = entry[2],
					["initial_count"] = entry[3]
				});
			}
			return output;
		}

		private static List<ReadableCardInfo> ToCardInfos(int[]? dbfIds)
		{
			var output = new List<ReadableCardInfo>();
			if(dbfIds == null)
				return output;
			foreach(var id in dbfIds)
			{
				var info = ToCardInfo(id);
				if(info != null)
					output.Add(info);
			}
			return output;
		}

		private static ReadableCardInfo? ToCardInfo(Card? card)
		{
			if(card == null)
				return null;
			var includeStats = ShouldIncludeStats(card);
			return new ReadableCardInfo
			{
				Name = card.LocalizedName ?? card.Name ?? "Unknown",
				Text = card.Text ?? string.Empty,
				Cost = card.Cost,
				Attack = includeStats ? card.Attack : null,
				Health = includeStats ? card.Health : null
			};
		}

		private static ReadableCardInfo? ToCardInfo(int dbfId)
		{
			if(dbfId <= 0)
				return null;
			if(CardInfoCache.TryGetValue(dbfId, out var cached))
				return cached;
			var card = Database.GetCardFromDbfId(dbfId, false);
			var includeStats = card != null && ShouldIncludeStats(card);
			var info = new ReadableCardInfo
			{
				Name = card?.LocalizedName ?? card?.Name ?? "Unknown",
				Text = card?.Text ?? string.Empty,
				Cost = card?.Cost,
				Attack = includeStats ? card?.Attack : null,
				Health = includeStats ? card?.Health : null
			};
			CardInfoCache[dbfId] = info;
			return info;
		}

		private static void ClearActionLog()
		{
			lock(ActionLock)
			{
				ActionLog.Clear();
				_actionSequence = 0;
				_lastActionSequenceSnapshot = 0;
			}
		}

		private static void LogAction(string action, string actor, Card? card, Dictionary<string, object?>? details = null)
		{
			if(!_running)
				return;
			var outputDetails = details;
			if(actor == "player" && (action == "play" || action == "hero_power"))
			{
				var currentMana = GetPlayerManaCurrent(Core.Game?.PlayerEntity);
				if(currentMana.HasValue)
				{
					var manaDetails = outputDetails == null
						? new Dictionary<string, object?>()
						: new Dictionary<string, object?>(outputDetails);
					if(_lastPlayerManaAction.HasValue)
						manaDetails["player_mana_delta"] = currentMana.Value - _lastPlayerManaAction.Value;
					manaDetails["player_mana_current"] = currentMana.Value;
					outputDetails = manaDetails;
					_lastPlayerManaAction = currentMana.Value;
				}
			}
			var playerEvent = GetPlayerEventName(action, actor);
			var entry = new ReadableAction
			{
				Sequence = System.Threading.Interlocked.Increment(ref _actionSequence),
				Turn = Core.Game?.GetTurnNumber() ?? 0,
				ActivePlayer = GetActivePlayerLabel(),
				Actor = actor,
				Action = playerEvent ?? action,
				Card = ToCardInfo(card),
				Details = outputDetails
			};
			AddAction(entry);
			if(Config.Instance.OllamaLiveEnabled && Config.Instance.OllamaSendEvents)
				OllamaLiveClient.EnqueueEvent(BuildEventPayload(entry));
			var shouldEmitSnapshot = Config.Instance.OllamaLiveEnabled && actor == "player" && (Core.Game?.PlayerEntity?.IsCurrentPlayer ?? false);
			if(shouldEmitSnapshot)
				EmitTurnSnapshot();
			var shouldWriteConsoleEvent = Config.Instance.ConsoleGameStatusLogging;
#if DEBUG
			shouldWriteConsoleEvent = true;
#endif
			if(shouldWriteConsoleEvent && playerEvent != null && ShouldEmitPlayerEvent(playerEvent))
				WriteConsoleEvent(entry);
		}

		private static void LogHeroPowerAction(string actor)
		{
			var player = actor == "player" ? Core.Game?.Player : Core.Game?.Opponent;
			var heroPower = GetCurrentHeroPower(player);
			LogAction("hero_power", actor, heroPower);
		}

		private static void LogAttackAction(string actor, AttackInfo info)
		{
			var details = new Dictionary<string, object?>
			{
				["defender"] = ToCardInfo(info.Defender)
			};
			LogAction("attack", actor, info.Attacker, details);
		}

		private static void LogChoiceOptions(ChoiceOptionsInfo info)
		{
			var readableOptions = BuildChoiceOptions(info.OfferedEntityIds);
			if(readableOptions.Count == 0)
				return;
			var action = IsDiscoverSource(info.SourceEntityId) ? "discover_options" : "choice_options";
			var details = new Dictionary<string, object?>
			{
				["count"] = readableOptions.Count,
				["options"] = readableOptions,
				["choice_type"] = info.ChoiceType.ToString()
			};
			LogAction(action, "player", null, details);
		}

		private static void LogChoiceChosen(ChoiceChosenInfo info)
		{
			var readableOptions = BuildChoiceOptions(info.OfferedEntityIds);
			var readableChosen = BuildChoiceOptions(info.ChosenEntityIds);
			var chosenIndices = GetChoiceIndices(info.OfferedEntityIds, info.ChosenEntityIds);
			var details = new Dictionary<string, object?>
			{
				["choice_type"] = info.ChoiceType.ToString()
			};
			if(chosenIndices.Count > 0)
			{
				details["chosen_indices"] = chosenIndices;
				if(chosenIndices.Count == 1)
					details["chosen_index"] = chosenIndices[0];
			}
			if(readableChosen.Count > 0)
				details["chosen"] = readableChosen;
			if(readableOptions.Count > 0)
				details["options"] = readableOptions;
			LogAction("choice_chosen", "player", null, details);
		}

		private static List<ReadableCardInfo> BuildChoiceOptions(IEnumerable<int> entityIds)
		{
			var output = new List<ReadableCardInfo>();
			if(entityIds == null)
				return output;
			foreach(var id in entityIds)
			{
				var info = ToChoiceOptionInfo(id)
					?? new ReadableCardInfo { Name = "Unknown option", Text = string.Empty };
				output.Add(info);
			}
			return output;
		}

		private static ReadableCardInfo? ToChoiceOptionInfo(int entityId)
		{
			if(entityId <= 0)
				return null;
			if(Core.Game?.Entities.TryGetValue(entityId, out var entity) != true)
				return null;
			var cardId = entity.CardId ?? entity.Info.LatestCardId;
			if(!string.IsNullOrEmpty(cardId))
			{
				var card = Database.GetCardFromId(cardId);
				var cardInfo = ToCardInfo(card);
				if(cardInfo != null)
					return cardInfo;
			}
			if(!string.IsNullOrEmpty(entity.Name))
				return new ReadableCardInfo { Name = entity.Name ?? "Unknown option", Text = string.Empty };
			return new ReadableCardInfo { Name = "Unknown option", Text = string.Empty };
		}

		private static List<int> GetChoiceIndices(IEnumerable<int> offeredEntityIds, IEnumerable<int> chosenEntityIds)
		{
			var indices = new List<int>();
			if(offeredEntityIds == null || chosenEntityIds == null)
				return indices;
			var offered = offeredEntityIds.ToList();
			foreach(var chosen in chosenEntityIds)
			{
				var index = offered.IndexOf(chosen);
				if(index >= 0)
					indices.Add(index + 1);
			}
			return indices;
		}

		private static bool IsDiscoverSource(int sourceEntityId)
		{
			if(sourceEntityId <= 0)
				return false;
			if(Core.Game?.Entities.TryGetValue(sourceEntityId, out var entity) != true)
				return false;
			return entity.GetTag(GameTag.DISCOVER) > 0;
		}

		private static Card? GetCurrentHeroPower(Player? player)
		{
			if(player == null)
				return null;
			var heroPowerEntity = player.PlayerEntities.FirstOrDefault(x => x.IsHeroPower && x.IsInPlay);
			return Database.GetCardFromId(heroPowerEntity?.CardId);
		}

		private static string GetActivePlayerLabel()
		{
			if(Core.Game?.PlayerEntity?.IsCurrentPlayer ?? false)
				return "player";
			if(Core.Game?.OpponentEntity?.IsCurrentPlayer ?? false)
				return "opponent";
			return "unknown";
		}

		private static void AddAction(ReadableAction entry)
		{
			lock(ActionLock)
			{
				ActionLog.Add(entry);
				if(ActionLog.Count > MaxActions)
					ActionLog.RemoveRange(0, ActionLog.Count - MaxActions);
			}
		}

		private static string? GetPlayerEventName(string action, string actor)
		{
			if(actor != "player")
				return null;
			return action switch
			{
				"play" => "PLAY_CARD",
				"attack" => "ATTACK",
				"hero_power" => "HERO_POWER",
				"end_turn" => "END_TURN",
				"discover_options" => "DISCOVER_OPTIONS",
				"choice_options" => "CHOICE_OPTIONS",
				"choice_chosen" => "CHOICE_CHOSEN",
				_ => null
			};
		}

		private static bool ShouldEmitPlayerEvent(string eventName)
		{
			if(eventName == "END_TURN" || eventName == "CHOICE_OPTIONS" || eventName == "CHOICE_CHOSEN" || eventName == "DISCOVER_OPTIONS")
				return true;
			return Core.Game?.PlayerEntity?.IsCurrentPlayer ?? false;
		}

		private static void WriteConsoleEvent(ReadableAction entry)
		{
			try
			{
				var payload = BuildEventPayload(entry);
				var json = JsonConvert.SerializeObject(
					payload,
					Formatting.None,
					new JsonSerializerSettings { NullValueHandling = NullValueHandling.Ignore }
				);
				Console.WriteLine(json);
				Debug.WriteLine(json);
			}
			catch(Exception ex)
			{
				Log.Error(ex);
			}
		}

		private static Dictionary<string, object?> BuildEventPayload(ReadableAction entry)
		{
			return new Dictionary<string, object?>
			{
				["type"] = "event",
				["event"] = entry.Action,
				["turn"] = entry.Turn,
				["active_player"] = entry.ActivePlayer,
				["actor"] = entry.Actor,
				["card"] = entry.Card,
				["details"] = entry.Details
			};
		}

		private sealed class ReadableAction
		{
			[JsonProperty("seq")]
			public int Sequence { get; init; }

			[JsonProperty("turn")]
			public int Turn { get; init; }

			[JsonProperty("active_player")]
			public string ActivePlayer { get; init; } = "unknown";

			[JsonProperty("actor")]
			public string Actor { get; init; } = "unknown";

			[JsonProperty("action")]
			public string Action { get; init; } = "";

			[JsonProperty("card")]
			public ReadableCardInfo? Card { get; init; }

			[JsonProperty("details")]
			public Dictionary<string, object?>? Details { get; init; }
		}

		private sealed class ReadableCardChange
		{
			public ReadableCardChange(ReadableCardInfo? card, int count)
			{
				Card = card ?? new ReadableCardInfo { Name = "Unknown", Text = string.Empty };
				Count = count;
			}

			[JsonProperty("card")]
			public ReadableCardInfo Card { get; }

			[JsonProperty("count")]
			public int Count { get; }
		}

		private sealed class ReadableCardInfo
		{
			[JsonProperty("name")]
			public string Name { get; init; } = "Unknown";

			[JsonProperty("text")]
			public string Text { get; init; } = string.Empty;

			[JsonProperty("cost", NullValueHandling = NullValueHandling.Ignore)]
			public int? Cost { get; init; }

			[JsonProperty("attack", NullValueHandling = NullValueHandling.Ignore)]
			public int? Attack { get; init; }

			[JsonProperty("health", NullValueHandling = NullValueHandling.Ignore)]
			public int? Health { get; init; }
		}

		private static bool ShouldIncludeStats(Card card)
		{
			return card.TypeEnum == CardType.MINION
				|| card.TypeEnum == CardType.WEAPON
				|| card.TypeEnum == CardType.HERO
				|| card.TypeEnum == CardType.LOCATION;
		}
	}
}
