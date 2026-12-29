---
name: bot-ai
description: "How the AI (bot) plays: the rule engine, how a card play is chosen (own-card plans, ISMCTS tree search, the die), how a board is valued in VP, space maps, personas, threats, delayed card values, and how to test a change (headless sims, temp scenarios, bot_compare, the log lines). Use before changing, tuning, debugging or explaining any AI decision."
---

# How the AI plays

Written 2026-12-03, kept current with master (last checked after the free-use and Rosie fixes). When the code and this guide disagree, the code wins; fix the guide.
Every file named below is under `scripts/C#/Cli/Bot/` unless a path says otherwise. Most classes open with a long doc
comment that is the best explanation of that piece: read it before changing the class.

## 1. Big picture

- The game asks every player, human or bot, through `InputRequest` prompts (play a card, pick a country, pick a unit,
  discard...). A bot answers the same prompts, on the host, from a serialized copy of the request
  (a field marked `[JsonIgnore]` never reaches a bot).
- One bot class answers every prompt: `Cli/RandomInputProvider.cs`. It builds a `BotDecision` (the prompt, its legal
  options), asks the **rules** (`BotRuleEngine`) for vetoes and scores, groups the options into tiers by score and picks
  inside the top tier. All randomness comes from one counted stream (`decision_seed`), so a seed replays a game exactly.
- Two places use the same bot:
  - **GUI AI seats**: `scripts/C#/Ai/AiSeatRuntime.cs`. `SeatRules` is the rule list. `SeatSwitches` are the valuation
    switches every seat plays with (`bot_material, bot_reach, bot_card_value, bot_scarcity, bot_threat, bot_pimc,
    bot_ismcts, bot_deck_tempo, bot_fund_builds, bot_tiebreak_nudges, bot_delayed_cards`), forced per faction with `BotSides.Force`. The skirmish
    screen's Normal/Hard AI choice per faction (`AiSeatRuntime.DifficultyOf`) changes only the start cards (§5): Normal gets none.
  - **Headless sims** (`cli=true sim=true`): every switch is off unless passed on the command line (see §9).
- A switch is read with `BotSides.Includes("bot_x", default, faction)`: values `all|none|AXIS|ALLIES`, so one side can
  play with a change and the other without.

## 2. The rule engine (every prompt)

`IBotRule` (read its doc comment): a rule **never picks**. It writes vetoes and scores into a `BotAdvice`; the engine
decides. Hard constraints: no randomness, no mutation of live state, never re-derive legality (the offer set is legal).

- Rules run in the fixed order of `BotRuleRegistry.All` (float sums depend on order; add new rules at the end).
- If the vetoes would leave no option, **all** vetoes are dropped (`Floored`), scores kept.
- `IBotLateRule.ApplyLate` runs after every rule's `Apply`: that is where the card-play search lives.
- Options within `tierWidth` of each other form one tier; the pick is uniform inside the top tier.

Rules (`Rules/`), with the prompt kinds they answer:

| Rule | Does |
|---|---|
| `no_hollow` | vetoes a card whose every effect is hollow now |
| `avoid_empty_battle`, `avoid_dead_battle_card` | no battle on an empty space / no battle card without a target, unless the empty-space battle sets off one of the faction's own table cards (`BotBattleFacts`: a per-card map of the spaces whose empty battle matches a trigger, built once a game; a once-per-turn card already used this turn no longer counts) |
| `prefer_vacant_deploy`, `prefer_supply_star_deploy`, `prefer_agenda_target` | deploy-target nudges (small, `BotNudge`) |
| `prefer_valuable_card` | **the card play** (HandCardPlay, ActivateCard). See §3. On an ActivateCard prompt it vetoes a table card valued below 0 that has no enemy piece to hit (one with a piece to hit is always used, the user's call), so the bot passes (scores alone never make it pass: Frontal Assault paid two cards to battle an empty space, 2026-12-12) |
| `prefer_valuable_target` | any target prompt: projects each option's own event and scores it in VP (§4); an action choice whose request lists `OptionTargets` (Guns and Butter) scores each action by its best target, and the danger veto applies to it |
| `prefer_cheap_recall` | empty unit pool: recall the piece whose loss costs least |
| `keep_cards_to_end` | vetoes spending extra cards (Reallocate, discard costs) if hand+deck would run out before the end |
| `give_up_worst_cards` | discards, Rosie the Riveter put-backs, Superior Planning reorders: by `DelayedCardValue.KeepValue` |
| `reallocate_for_builds` | exists, off (measured worse) |

## 3. How a card play is chosen (`Rules/PreferValuableCardRule.cs`)

**Apply** (every rule-consult): for each playable card

- `values[i]` = `ProjectionValuer.ValueCard`: play the card on a fork of the live board with greedy targets, run the
  after-reactions it opens (`ReactionForecast`), and value the board (§4). `null` = cannot be projected (unvalued).
- `later[i]` (HandCardPlay, `bot_delayed_cards`): for a Status/Response, `DelayedCardValue.Of` = what it is worth on later
  turns (own-turn firings, enemy-turn firings, card-quality cards), discounted by `bot_delayed_discount` 0.5. Plus
  `BotPersonas.PlayBonus` for a card the persona's agenda names. Not for a Response whose delayed value is 0 (no coming turn sets it off): Japan put down China Offensive with no army near China instead of landing there (2026-12-03).

**ApplyLate** (only on our own play step, with `bot_pimc` or `bot_ismcts` on):

0. **Free start-of-turn Statuses first**: a Status on our table used without spending the play (Superior Planning,
   Volkssturm; `CardLogic.IsFreePlayStepActivation`) is picked before anything else unless its value is negative, since
   after a card its "beginning of your turn" is gone. Logged `PICK X: free start-of-turn ... first, the play stays`. The
   prompt then comes back for the real card. One with a negative value is dropped from the comparison.
1. **Danger first** (`BotDanger`, `bot_danger`): if an enemy can attack a held star, the capital or the vital sea, only the
   cards that clear it are compared (no enemy piece left in or next to the space); else a card that takes an empty star.
   Logged `PICK X: danger at ...`. A card that only part-answers it (one of two Navies) is searched beside the best others
   (`part answer to the danger at ...`). Planning (step 3) can still drop it.
2. **Shortlist**: the best `bot_pimc_top` (5) cards (copies of one card count once, so three Build Armies cannot fill planning's 3 slots) by `value + later + threat bonus` (`BotThreats.Bonus`: capital /
   vital-sea intruder pressure on the 1-10 scale).
3. **Own-card plans** (`Agent/OwnPlans.cs`, `bot_own_plans`, default all): every order of the hand over our next
   `bot_plan_turns` (3) own turns, **every other faction idle**, cheap. Pass is a first choice too. Keeps the best
   `bot_plan_keep` (3) first cards; each kept card carries its plan (the cards for our turns 2 and 3).
   Logged `PLANS X 3 turns in N ms: A > B > C = v; ...`. `bot_own_plans=none` restores the pre-plan search.
4. **Search** each kept card against enemy replies: `IsmctsSearch.Values` (AI seats) or `PimcSearch.Values`. The result is
   each card's **gain over passing**, in VP. Since 2026-12-03 the gain is the mean of the per-deal differences (card lane minus pass lane on the same deal) with the top and bottom `bot_ismcts_trim` (10%) cut: one enemy tree choice flipping between lanes swung single deals by 34 VP. Logged `ISMCTS X 2x12 passes (n dropped early), depth D (plans), N cards in M ms: card=v ...`.
5. Total = `search + later + threat`. **Reallocate Resources** stays only if it beats the best other play by
   `bot_reallocate_lead` (1.5x). Logged `REALLOCATE ...` when dropped.
6. **The die** (`bot_die`, default all): every play within `max(bot_die_margin 1 VP, bot_die_margin_share 15% of best)` of
   the best goes on a value-weighted die (chance ∝ value above the margin floor), seeded per decision. Copies of one card
   count once. Logged `PICK X: die over 2 plays within m of the best b: A 63%, B 37% -> B`.
7. The pick is scored and every other card is held just under it, so no other rule can lift a card over it.
   Logged `ISMCTS RANK X: A=10 (v, later l, threat +t), B=6.8 (...)`, 1-10 scale, raw VP in brackets.

Important consequence: the search number is **"play this now" versus "pass now and play the best plan after"**. Most
cards lose little by waiting a turn, so search values are often small, and `later` (a whole-game estimate) can decide.

## 4. How a board is valued (`Agent/ProjectionValuer.cs`)

Everything is in **victory points, relative to the live board, for our team minus the enemy team**
(`ValueCore` → `TeamDelta(team) − TeamDelta(enemy)`). Per team, summed over its factions:

| Term | Meaning | Switch / weight |
|---|---|---|
| score | VP gained on the fork now (minus projected charges) | always |
| supply-star income | VP/turn from stars × `Horizon` (rounds left). The VP formula mirrors `StepRules.AddVictoryPoints` in `VpMath` (a solo star pays 2; sharing a star with a teammate is team-neutral; a star pays only a faction it is a Supply space for, `BoardState.IsSupplySpace`, so Ukraine pays the Axis nothing under Scorched Earth) | always |
| threat | with `bot_threat`, a star an enemy can attack loses `bot_threat_rounds` (0.5) rounds of income (×0.5 if our team can hit every attacker first) | AI seats |
| status VP | Status-card VP/turn × min(horizon, `bot_status_turns` 5) | `bot_value_status` all |
| material | each piece worth its space (`SpaceMaps`, §5) × `bot_material_vp` (1) | AI seats |
| reach | half (`bot_reach_weight`) of the income our best next build could add, for the rounds before an enemy could get there | AI seats |
| cards | each card gained/lost × `CardWorth` (mean play value of the hand, ≥ 1). With `bot_scarcity`: a hand card lost costs a play (its own **price**, `HandPrices`, ≥ average, ≥ agenda floor); a deck card lost `bot_deck_card_vp` (1); turns the cards cannot cover cost a play + 1 VP each | AI seats |

`Horizon` = max(MaxRound − Round, 1). Caches (`CardWorth`, prices) are per board state; `ForgetCaches` drops them.

**A finished game** (a search leaf where `PimcSearch.FinishTurn` reported `over`: a 30-point lead or the round limit)
is not valued as a board: `ProjectionValuer.Leaf` gives ±(`bot_win_vp` (100) + rounds left), won or lost (Axis wins
ties), from `Outcome`. Used by every ISMCTS/OwnPlans/PIMC leaf. Before (2026-12-07) a finished board counted no more
income and scored below playing on, and a later win with a wider margin beat an earlier one: the US held Patton
Advances (−12 vs pass) although every Patton lane won by a 30-point lead the next turn; now it plays it (+135).
The rounds-left term breaks ties between wins (sooner is better) and losses (later is better). Margin no longer counts
once the game ends, so a side that loses in every sampled lane sees no difference between its cards. `bot_win_vp=0`
restores the board value.

Pieces of supporting code: `VpMath` (exact VP formula and reach), `MapDistance` (steps between spaces),
`BoardAssessment` / `BotAgenda` / `Goal` / `Proposers/` (a board read; **nothing decides on it yet**).

## 5. Space maps and personas

- `Agent/SpaceMaps.cs` (`bot_space_maps`, all): per faction, own value = decay^steps from the capital (US 0.9, UK/Japan
  0.85, else 0.8), ×1.5 on a supply star, +0.2 per mention in its own deck. Enemy map: 0.2 per enemy-deck mention in a
  danger clause (eliminate/battle) or a hold/deny clause. A piece's worth = own − enemy, scaled by **use**
  (`bot_space_forward`): 1 on a held star, else 0.7^steps to the nearest star the team does not hold. One piece per team
  per space counts; a second gives "footing" only (`bot_space_shared`). Dump with `space_maps_out`.
- `Agent/BotPersonas.cs` + `assets/data/QGData_Personas.json` (`bot_personas`, all): each faction rolls a persona from the
  game seed (`bot_persona_GERMANY=Barbarossa` forces one). A persona follows one **agenda**: target spaces pull space value
  (weight × 0.75^steps × `bot_agenda_weight`; a negative weight is a space to avoid: `bot_agenda_avoid_vp` (5) VP per piece there per unit of weight, on that space alone. Road to India avoids the Balkans, Eastern Europe, the Ukraine, Russia and Moscow; avoiding only the east beyond the Balkans did not stop its Balkans opening, 2026-12-03), its cards get a VP floor when the bot weighs giving them up, and agenda
  Status/Response cards add 0.5 × floor to their play value (a Response no coming turn can fire gets none). Switch rules move to another agenda after
  `bot_agenda_min_turns` (5) own turns (logged `AGENDA ...`). The user edits the JSON; persona traits and the "purpose"
  roll were removed 2026-12-02.
- **Start cards** (`StartCards` per persona, `bot_persona_cards`, all): an AI seat's persona is dealt these in its opening
  hand. `GameModeMultiplayerDefault.ShuffleDecks` moves them to the top of the shuffled deck (inside the shuffle's
  history entry, which names no cards), logged `AI persona X starts with ...`. A person's faction gets none, nor does a Normal AI. Drafted
  2026-12-03 as the start agenda's two highest-rated Status/Response cards; a faction-wide `StartCards` list comes first
  (Germany Forced Conscription or Build Army, UK Build Navy). An entry may be a **chance group**, a list such as
  `[ "A", "B", "C" ]`: one of its cards, each as likely, rolled from the game seed, faction and entry index
  (`BotPersonas.Mix`, a SplitMix hash; a plain `new Random(seed + k)` followed the persona roll). `give_up_worst_cards` vetoes discarding a start card until the faction's
  first card play (`BotPersonas.IsStartCard`), so the opening discard keeps them.
- `Agent/BotThreats.cs`: an enemy piece at/next to the capital or in the vital sea presses the cards, discards and targets
  that deal with it. `Agent/BotDanger.cs` reads the same threats for the danger-first step in §3.

## 6. Cards that pay later

- `Agent/DelayedCardValue.cs` — what a Status/Response in hand is worth beyond the turn it goes down (the `later` in §3):
  own turns (each hand/deck card played next turn with the card on the table and without), enemy turns (the few events an
  enemy turn could bring: battles on pieces in reach, builds, EW cards, each played with and without), and card quality
  (Rosie the Riveter, Women Conscripts, Superior Planning, Rationing: priced by how much better than an average draw).
  Capped at `bot_status_turns`, discounted 0.5, cached `bot_delayed_refresh` rounds. `KeepValue` (for discards) =
  max(play now, `HeldCardValue`) plus, for a Status/Response, the better of its delayed value and one later firing.
- `Agent/HeldCardValue.cs` (`bot_held_value`, all) — a hand card's worth if kept for the next `bot_held_turns` (6) own
  turns, in sampled futures, best turn, decayed `bot_held_decay` (0.8) per turn. Used for discards, not the card play.
- `Agent/EnemyTurnValue.cs`, `Agent/TurnLookahead.cs` — older lookahead (`bot_enemy_turns`, `bot_lookahead`), off.

## 7. The search (`Agent/IsmctsSearch.cs`, `Agent/PimcSearch.cs`, `Agent/TurnSimulator.cs`)

- **Hidden cards**: each pass deals every other faction's hand afresh from what it could hold (hand+deck pooled) and
  shuffles our own deck (`PimcSearch.Deal`). The bot never reads hidden cards.
- **Lanes**: every root choice (each card + pass) is searched over the **same deals and dice**, in its own subtree, so the
  luck of the deal cannot decide (before lanes, do-nothing cards came out ±10 VP). Lanes share nothing: thread count
  never changes a pick. Each lane still grows its own enemy tree, so an enemy choice can flip between lanes on one deal (the UK battling Western Europe on the last ply, past Germany's answer); the trimmed paired gain keeps such a flip from deciding.
- **Tree**: `bot_ismcts_trees` (2) × at most `bot_ismcts_iterations` (12) passes. Enemy choices minimise our value, teammates
  maximise it (UCB, `bot_ismcts_c` 0.7, widening 1+√n). Past the tree, every other faction plays its best build or battle a turn (`bot_ismcts_build_battle_replies`, all: one copy each of Build Army, Build Navy, Land Battle, Sea Battle on a fork, the worst board for us kept for an enemy, the best for a teammate; a random card if it holds none). A random card let the Soviets leave Moscow and the Ukraine open, so Italy's march there looked worth 25 VP (2026-12-03).
- **Stops when clear** (2026-12-29): after 4 and 8 passes a tree (`bot_ismcts_checks`, `none` = off) a card further behind the best than the die's
  margin and `bot_ismcts_clear` (1.5) standard errors of their paired difference is dropped, and the search ends once one card is left
  (`StillClose`). It keeps its gap to the card it lost to. Reallocate and over-budget cards may be refused later, so they never drop another card.
  Counted in passes, not time, so a seed still replays anywhere. Against 24 passes on the same positions: 30% of the board copies, 56 of 58 picks the
  same, no worse by an independent search. `bot_ismcts_iterations=24 bot_ismcts_checks=none` restores the old search.
- **Empty-space battles in the search**: a projection tries an empty space only where it sets off one of the battler's table cards (one empty space if nothing else is left), and `Legal` leaves out a battle card with nothing to hit or trigger. 90% of the battle targets tried were empty spaces, all worth exactly 0; dropping them cut applies 17% and the search 21% on the same positions (2026-12-07).
- **Our own later turns**: with plans, the lane plays its plan's card on our turns 2 and 3 (the best card on a fork when
  the planned one is no longer legal). Without plans, `bot_ismcts_own_all`: try every legal card, keep the best board.
- **Depth**: `bot_ismcts_depth` (7) turns; with plans, raised to reach our 3rd turn (6 factions × 2 + 1 = 13).
- **A pass** pays the live penalty: discard the cheapest card, or −1 VP with an empty hand. For the searching faction's
  own live hand cards, "cheapest" is the live discard's order (`GiveUpWorstCardsRule.Keeps`, noted in
  `PimcSearch.NotePutBacks`, `bot_keep_discards`, all; logged `KEEPS`); other cards go by play-now price. By price alone a
  dead Theater Shift tied with Patton Advances (worth ~0 now, a lot after a Land Battle), the pass threw Patton away, and
  replaying every US piece in place looked 17 VP better than passing (2026-12-07). Costs the held values, ~1.5–2 s a choice.
- **A turn's automatic steps** (supply, VP, discard, draw, end) run on the fork through `TurnSimulator.RunStep`, the same
  `StepRules` the live game uses (`turn_check=true` proves it against a live game). Forkable step mutators run
  (`IForkableStepMutator`, e.g. Rosie). Reaction windows inside steps and the Total War Air step are not simulated.
- **Free uses on forks** (`IsmctsSearch.FreeUses`): at the start of every later turn in the tree and every planned turn,
  the actor's free start-of-turn Statuses are used first (projected with greedy targets), and they are never a turn's play
  (`Legal` leaves them out).
- **Rosie on forks**: before a search, `PimcSearch.NotePutBacks` lists the live hand cards `give_up_worst_cards` would put
  back (keep value below an average draw); at the searching faction's Discard step on a fork, Rosie puts back those
  still in hand. Other factions' hands are dealt, so they put back nothing.
- A Status/Response root that our own next turn fires gets a small bonus (`bot_own_trigger`, 5% of its gain × fired share).
- Cost before the 2026-12-29 speed work (stopping when clear, no nested threads on forks; 16 threads, 8-round base game, 2026-12-07): a search takes ~1 s in round 1 and ~4–5 s in rounds 4–6 (27–36 s of
  CPU), then falls as the game end shortens it. The growth is reaction forecasts: as Status/Response cards fill the tables,
  each projected play opens reactions (Blitzkrieg, Bias for Action...) with their own greedy target picks; from round 2 to 5
  valuations went 83k → 293k and empty-space battles 0.6k → 53k. `bot_perf=true` profiles.
- **Never time searches with `verbose=true`**: ReactionForecast prints a FORECAST line per reaction from every search
  thread, 13–20k lines a search by round 4, and the threads queue on the log. The same game's searches took 15–66 s
  with verbose and at most 5.2 s without. GUI seats never set verbose.

## 8. Known gaps (as of 2026-12-03)

- **`later` decides too many picks** since plans: search values shrank (the pass lane plays the good cards a turn later), so
  Statuses with search ~0 and later 2–6 (Rosie, Rationing, Kamikaze, Moscow) win. Idea: count `later` only past the plan's turns.
- **Rosie the Riveter on forks** puts back only the live hand's cards worth less than an average draw (§7); cards drawn
  on a fork are never put back, so its later-turn value is still underestimated. Measuring the put-backs costs ~0.6 s for
  the US while Rosie is in hand or on the table.
- A test position started at round 2 with full decks (Germany + Superior Planning) slowed to 20–60 s per search by round 6.
  Measured with `verbose=true`, which inflated a base game's late searches about 10× (§7); not remeasured without it.
- Reallocate can still look good when the search draws lucky cards (max over fresh draws is clairvoyant).
- Reactions are not tree nodes; follow-up target prompts do not remember the searched plan.

## 9. Testing a change

The user's rules (see memory): judge AI changes by **example picks that look sensible**, not win-rate batches; base game
only (no Total War); never run `tests/run-all.sh` / `run-cli.sh`; always pass `--log-file` to headless runs (else the GUI
log is clobbered); commit and fast-forward master after each change (the user plays from the main checkout).

**Headless game** (Godot at `C:/Users/Huggles/Desktop/Godot/Godot_v4.7.1-stable_mono_win64_console.exe`, run from the repo root, `dotnet build` first):

```
G=".../Godot_v4.7.1-stable_mono_win64_console.exe"
A="cli=true sim=true seed=42 decision_seed=3 scenario=Scenario_Basic verbose=true bot_pass=0 bot_discard=0 \
 bot_rules=no_hollow,avoid_empty_battle,avoid_dead_battle_card,prefer_vacant_deploy,prefer_supply_star_deploy,prefer_valuable_card,prefer_valuable_target,prefer_cheap_recall,prefer_agenda_target,keep_cards_to_end,give_up_worst_cards \
 bot_material=all bot_reach=all bot_card_value=all bot_scarcity=all bot_threat=all bot_pimc=all bot_ismcts=all bot_deck_tempo=all \
 bot_fund_builds=all bot_tiebreak_nudges=all bot_delayed_cards=all"
"$G" --headless --log-file <scratch>/x.log --path . -- $A < /dev/null > <scratch>/x.txt 2>&1
```

That is the AI-seat setup for all six factions; a whole game takes 20–40 min, so run it in the background. `sim_max_turns=N`
stops early. Strip colours before grepping: `sed 's/\x1b\[[0-9;]*m//g'`.

- **Compare**: add `bot_compare=bot_own_plans` (any switch list): each decision is also scored with those switches off,
  and every changed pick is logged `DIFF HandCardPlay FACTION [-] now=A before=B`. Multi-select prompts (Reallocate
  discards) always show as DIFF; judge single-pick prompts.
- **A position**: write a temporary `assets/data/scenarios/Scenario_TempX.json` (`startingFaction`, `startingRound`,
  per faction `unitDeployments`, `initialCards` = on the table, `initialHandCards`, `startingVP`), run with
  `scenario=Scenario_TempX`, and delete it afterwards. A GUI game's seed rebuilds its deal.
- **Tracing a search**: `bot_ismcts_trace=true` (with verbose) logs every pass of every lane: `TRACE tree T <root> #i v=<score> | <each turn: XX:card, * planned, + best own> | <each faction: score[spaces]>`. Pair `pass #i` with `<card> #i` to see which deals decide a gain.
- **Log lines to grep**: `CARDWORTH`, `PLANS`, `ISMCTS ... passes`, `ISMCTS RANK`, `PICK`, `REALLOCATE`, `AGENDA`,
  `BOT <Kind> <FACTION> offered=n vetoed=m <- choice [card/step]`, `DIFF`.
- Before explaining a search value, trace the lanes (end boards per root choice); guesses about the horizon have been wrong.
