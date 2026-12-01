# What the AI thinks each Status and Response card is worth

2026-11-28. Every base-game Status and Response card (68), priced the way a Hard AI seat prices it, at the opening
discard and later in the game, with what each number is made of and why it is wrong.

## How a table card in hand is priced

`keep = max(now, held) + delayed` (DelayedCardValue.KeepValue). The discard rule (GiveUpWorstCardsRule) then floors
Builds and Battles at 1.05 × the average card, Status/Response cards that fire on a Build or Battle ("engine") at the
average card, and adds the faction's traits.

- **now** — ProjectionValuer.ValueCard: the card played this turn. For a Status this puts it down *and runs its steps*;
  for a Response it runs its steps from the hand. `-` means a step cannot be projected on its own (null).
- **held** — HeldCardValue: the card played at the start of the faction's next turn, in sampled futures.
- **own** — DelayedCardValue.OwnTurns: each card of the faction's hand and deck (a Response: hand only) played on its
  next turn with the card on the table and without, plus a start-of-turn activation.
- **enemy** — DelayedCardValue.EnemyTurns: each enemy's next turn: a battle on each of our pieces in its reach, a
  build in each space it can build in, each of its EW cards, played with the card and without.
- **quality** — Rosie, Superior Planning, Women Conscripts and Rationing replace *own* by a formula on hand-card values.
- **delayed** = 0.5 × (own + enemy).

Yardstick at the opening (seed 42, round 1, 19 rounds left): a Build Army or Build Navy with a good target is worth
19–20; a Land or Sea Battle with no target next turn 0 (floored to the average card in the discard rule).

## The causes

| | Cause | Effect | Where |
|---|---|---|---|
| **A** | **Each firing pays for 2 rounds.** Since 799ece03 a firing's gain is valued over half of min(rounds left, `bot_status_turns`=5) = 2 rounds of income, and at most about one firing is expected in 5 turns (`plays = min(1, 5 / cards in hand+deck)` per copy). A Build Army played now is valued over all 19. | An extra Army from Blitzkrieg is worth ~1/20 of the same Army from a Build Army. +1 VP a turn from a VP Status firing = 2 VP. Lifting the cap (`bot_status_turns=19`) multiplies the engines ~10× but leaves the zeros at zero. | DelayedCardValue.Of / Firing |
| **B** | **Only the next turn is looked at.** Own-turn: the trigger needs a target on the faction's very next turn. Enemy-turn: threats come only from enemy pieces in reach now. | At the opening almost nothing is in contact, so every defensive Response, every "when you battle" card without a target next turn and every VP card whose spaces are 2+ moves away is 0. The value appears only once contact is already there. | OwnTurns, EnemyTurns, Threats |
| **C** | **Start-of-turn activations only measure in a Play step (bug; FIXED 2026-12-01: TurnOf now lands on the Play step).** TurnLookahead.TurnOf changes the turn but keeps the live TurnStep; these cards' triggers need `IsPlayCardStep`. | Conscription, Volksturm, Free France, Resistance, Bravado, Guards, AVG, Mobile Force and Defense of the Motherland measure 0 at the opening discard and at every end-of-turn discard. Conscription: own 0 at the opening, 17.4 at a round-4 Play step. | DelayedCardValue.Activation |
| **D** | **Phantom play value.** `now` runs a Status card's steps as if it fired the turn it goes down (PlayCard steps: true), and a Response's steps from the hand. | Wartime Production 19.4 (an extra Army without any Build Army), Conscription 17.8, Mobile Force 19.6, Defense of the Motherland 19.4–22.3, Guards +10.1; negative for Frontal Assault −7…−10.6, Stavka −3.5, Royal Navy −2…−8.8. The same numbers rank the hand for the ISMCTS card search (PreferValuableCardRule), so a negative one is never searched. | ProjectionValuer.ValueCard → ProjectCard → PlayCard |
| **E** | **"Can't project" = an average card.** When `now` is null, KeepValue falls back to the average card (and still adds the delayed part). | Whether a card is kept at the average or at ~0 depends on whether its steps can be projected in a vacuum: Atlantic Wall 7.1 vs Blitzkrieg 0.4; Bias for Action 7.1 vs Synthetic Fuel 0.5; Destroyer Transport/SNLF 3.9 vs Surprise Attack/China Offensive 0; Rasputitsa 3.5 vs Moscow 0; Superior Planning gets the average on top of its quality value. | DelayedCardValue.KeepValue |
| **F** | **Card-quality cards are priced in another currency.** Their formula uses hand-card play values (19-round values), so they come out 10–30× the engines, and swing with how good the hand looks this turn. | Rosie 10.9 (the US keeps it over three Land Battles at the opening), Superior Planning 11.8, Women Conscripts 8.7 → 1.5 (round 4) → 8.4 (round 7); Rationing 0.1 for the UK because its whole hand measures 0. | DelayedCardValue.Quality |
| **G** | **VP Status cards count 5 Victory steps at most.** `statusVp = rate × min(rounds left, 5)`. | Unimpeded Merchant Shipping is worth 5 at the opening though it scores every round the Allies stay out of Hawaii. Applies to every "+1 VP during your Victory step" card once its condition holds. | ProjectionValuer.Value |
| **H** | **Enemy targets are uniform.** A threat's chance is the enemy's share of Land/Sea Battles ÷ the number of spaces it can attack, so the capital is as likely as a backwater; and the piece saved is worth only its board value, which is often ~0. | Moscow, when Germany could attack it: +5.9 per save × 3.6 % → about 0.5. Leningrad was matched to a real German attack on its Army in Russia, and the forecast declined the block: saving that Army was worth nothing on the board it projected. | EnemyTurns / Threats |
| **I** | **The EW check stops at the first dud.** Per enemy, the first EW card that shows no gain switches the EW check off for the rest of that enemy's EW cards. | Jet Fighters is 0 everywhere: the UK's Bomber Command can be pointed at Italy instead (fair), but then the US's B-24 targets only Italy and the US's other EW cards are never tried. Skilled Pilots and ASW Tactics only count one EW card per enemy. | EnemyTurns (`ewMatters`) |

## What it does to the opening discard

Lowest keep first; the bottom three go. Status/Response cards in **bold**.

| Seed | Germany | UK | Japan | Soviets | Italy | US |
|---|---|---|---|---|---|---|
| 42 | Subs Lead the Battle, **Swedish Iron Ore**, Subs Enforce Blockade | **Resistance, Loyal to the Crown, Mackenzie King** | **Kwantung Army, Battleship Repair, Kamikaze** | 3 of Tito / General Winter / **Stalingrad** / Trans-Siberian (tied) | **Romanian Reinf., Monte Cassino, Impero Italiano** | Land Battle ×3 (keeps **Rosie**, **Aircraft Carriers**) |
| 7 | Plunder, Subs Lead the Battle, **Swedish Iron Ore** | **Defensive Posture, Loyal to the Crown, ASW Tactics** | **GEACPS, Battleship Repair, Banzai Charge** | **Scorched Earth, Shvernik**, Vasilevsky | **Anti-Communist, Mare Nostrum, Balkan Resources** | Guadalcanal, Land Battle ×2 |
| 99 | Subs Lead the Battle, V-Weapons, Sea Battle | King Peter, **Loyal to the Crown, Royal Navy** | **GEACPS, Unimpeded Merchant Shipping, Banzai Charge** | **Shvernik**, Trans-Siberian / Tito / **Leningrad** (tied) | **Monte Cassino, German Reinf. Counterattack, Romanian Reinf.** | B-29, SBD Dauntless, Sea Battle (keeps **Wartime Production** 25.9 and **Superior Shipyards** 24.7: phantom) |

Italy and Japan throw away three table cards on every deal; the UK on two of three. The US keeps its table cards,
but for the wrong reasons (F, D).

## Every card

Keep = the opening value on seed 42 (deck cards moved into the hand to be priced). Seed 7, Round 4 (Germany's
turn, game turn 19) and Round 7 (game turn 42) are the keep values in those positions; `·` = not in that faction's
hand or deck then. Rounds 4 and 7 come from a cheap-bot game on seed 42, so contact there is whatever that game made.

**Verdicts:** 49 under, 9 average by accident, 3 right by accident (phantom), 1 phantom, 3 over (vs the
engines), 1 erratic, 2 about right (UK's India/Australia, through the build-reach term rather than the card logic).

### Germany — average card 7.84, Build Army 19.8, Land Battle 0 (kept at 8.2 by the floor)

| Card | Type | Keep | now / held / own / enemy | Seed 7 | Round 4 | Round 7 | Verdict | Causes |
|---|---|---:|---|---:|---:|---:|---|---|
| Abundant Resources | Status | **0** | 0 / 0 / 0 / 0 | 0 | 0 | 1.29 | Under | B G |
| Atlantic Wall | Status | **7.13** | - / 0 / 0 / 0 | 6.01 | 1.77 | 8.19 | Average by accident | E B H |
| Bias for Action | Status | **7.13** | - / 0 / 0 / 0 | 6.01 | 1.54 | 7.05 | Average by accident | E A B |
| Blitzkrieg | Status | **0.43** | -1 / 0 / 0.86 / 0 | 0.43 | 1.68 | 2.12 | Under | A B |
| Conscription | Status | **17.8** | 17.8 / 0 / 0 / 0 | 17.8 | 16.08 | 28.38 | Right by accident at the opening | D C |
| Dive Bombers | Status | **0** | -1 / 0 / 0 / 0 | 0 | 0 | 0 | Under | A B D |
| Jet Fighters | Status | **0** | 0 / 0 / 0 / 0 | 0 | 0 | 0 | Under | I B |
| Superior Planning | Status | **11.81** | - / 0 / 9.37 / 0 | 12.04 | 8.78 | 13.92 | Over (vs the engines) | E F |
| Swedish Iron Ore | Status | **0.34** | 0 / 0 / 0.69 / 0 | 0.34 | 0 | · | Under | A G |
| Synthetic Fuel | Status | **0.45** | -2 / 0 / 0.91 / 0 | 0.45 | 1.44 | 2.58 | Under | A |
| Volksturm | Status | **0** | -1 / 0 / 0 / 0 | 0 | 0 | 0 | Under | C B |
| Wolf Packs | Status | **0.86** | 0 / 0 / 1.72 / 0 | 0.86 | 0.87 | · | Under | A |

### United Kingdom — average card 1 (floor: every UK hand card measures ≈0 at the opening, Build Army included)

| Card | Type | Keep | now / held / own / enemy | Seed 7 | Round 4 | Round 7 | Verdict | Causes |
|---|---|---:|---|---:|---:|---:|---|---|
| ASW Tactics | Response | **0.15** | 0 / 0 / 0 / 0.31 | 0.15 | 0.19 | 0.3 | Under | I A |
| Australia Forms the Directorate of Manpower | Status | **20.43** | 19 / 19 / 2.85 / 0 | 20.43 | 16 | 14.03 | About right | (reach term) |
| Defensive Posture | Response | **0** | 0 / 0 / 0 / 0 | 0 | 0 | · | Under | B H |
| Destroyers | Response | **0** | 0 / 0 / 0 / 0 | 0 | 0 | 0 | Under | B H |
| Enigma Code Cracked | Response | **1** | - / 0 / 0 / 0 | 3.49 | 4.61 | 9.02 | Average by accident | E |
| Free France | Status | **1** | - / 0 / 0 / 0 | 3.49 | 4.61 | 7.89 | Average by accident | E C |
| Lord Linlithgow Declares India to Be at War | Status | **20.51** | 19 / 19 / 3.02 / 0 | 20.51 | 0 | 0 | About right | (reach term) |
| Loyal to the Crown | Response | **0** | 0 / 0 / 0 / 0 | 0 | · | · | Under | B |
| Mackenzie King Drafts the National Resources Mobilization Act | Status | **0** | 0 / 0 / 0 / 0 | 0 | 0 | · | Under | B G |
| RAF | Response | **0** | 0 / 0 / 0 / 0 | 0 | · | · | Under | B H |
| Rationing | Response | **0.08** | 0 / 0 / 0.16 / 0 | 1.6 | 2.91 | · | Under | F |
| Resistance | Status | **0** | -2 / 0 / 0 / 0 | 0 | · | · | Under | C D |
| The Royal Navy | Status | **0** | -2 / 0 / 0 / 0 | 0 | 0 | · | Under | A D |

### Japan — average card 3.92, Build Navy 19.6, Build Army / Sea Battle 0

| Card | Type | Keep | now / held / own / enemy | Seed 7 | Round 4 | Round 7 | Verdict | Causes |
|---|---|---:|---|---:|---:|---:|---|---|
| Banzai Charge | Response | **0** | 0 / 0 / 0 / 0 | 0 | 0 | 0 | Under | B A |
| Battleship Repair | Response | **0** | 0 / 0 / 0 / 0 | 0 | 0 | · | Under | B H |
| China Offensive | Response | **0** | 0 / 0 / 0 / 0 | 0 | · | · | Under | B A |
| Destroyer Transport | Response | **3.92** | - / 0 / 0 / 0 | 3.92 | · | · | Average by accident | E |
| Fall of Singapore | Response | **0.37** | 0.37 / 0 / 0 / 0 | 0.37 | 4.37 | · | Under | B D |
| Forward Bases | Status | **0** | 0 / 0 / 0 / 0 | 0 | 0 | 0 | Under | B G |
| Greater East Asia Co Prosperity Sphere | Status | **0** | 0 / 0 / 0 / 0 | 0 | 0.88 | · | Under | B G |
| Imperial Designs | Status | **0** | 0 / 0 / 0 / 0 | 0 | 0 | · | Under | B G |
| Kamikaze | Response | **0** | 0 / 0 / 0 / 0 | 0 | 0 | · | Under | B |
| Kwantung Army | Response | **0** | 0 / 0 / 0 / 0 | 0 | 0 | · | Under | B H |
| Mobile Force | Response | **19.6** | 19.6 / 0 / 0 / 0 | 19.6 | 0.85 | 0.68 | Right by accident at the opening | D C A |
| Special Naval Landing Forces | Response | **3.56** | - / 0 / 0 / 0 | 3.56 | · | · | Average by accident | E |
| Surprise Attack | Response | **0** | 0 / 0 / 0 / 0 | 0 | · | · | Under | B A |
| Truk | Response | **0** | 0 / 0 / 0 / 0 | 0 | 0 | 0 | Under | A B |
| Unimpeded Merchant Shipping | Status | **5** | 5 / 5 / 0 / 0 | 5 | 5 | 3 | Under | G |

### Soviet Union — average card 3.88, Build Army 19.4–23.2, Land Battle 0

| Card | Type | Keep | now / held / own / enemy | Seed 7 | Round 4 | Round 7 | Verdict | Causes |
|---|---|---:|---|---:|---:|---:|---|---|
| Defense of the Motherland | Response | **19.4** | 19.4 / 0 / 0 / 0 | 19.4 | 0.29 | 22.42 | Right by accident at the opening | D C A |
| Frontal Assault | Status | **0** | -7.05 / 0 / 0 / 0 | 0 | 0 | 0 | Under | A D |
| Guards | Status | **3.53** | - / 0 / 0 / 0 | 4.19 | 0 | 10.12 | Erratic | E D A |
| Leningrad | Response | **0** | 0 / 0 / 0 / 0 | 0 | 0 | 0 | Under | B H |
| Moscow | Response | **0** | 0 / 0 / 0 / 0 | 0 | 0 | 0 | Under | B H |
| Rasputitsa | Response | **3.53** | - / 0 / 0 / 0 | 2.23 | 5.22 | 5.77 | Average by accident | E B H |
| Scorched Earth | Status | **0** | 0 / 0 / 0 / 0 | 0 | 0 | 0 | Under | B |
| Shvernik's Evacuation Council | Status | **0.87** | 0 / 0 / 1.74 / 0 | 0.87 | 0 | 1.43 | Under | A |
| Stalingrad | Response | **0** | 0 / 0 / 0 / 0 | 0 | · | · | Under | B H |
| Stavka Forms Artillery Corps | Status | **0** | -3.53 / 0 / 0 / 0 | 0 | 0 | 0 | Under | A D |
| Women Conscripts | Status | **8.67** | 0 / 0 / 17.34 / 0 | 8.77 | 1.41 | 8.36 | Over (vs the engines), erratic | F |

### Italy — average card 1 (floor: every Italian hand card measures ≈0 at the opening)

| Card | Type | Keep | now / held / own / enemy | Seed 7 | Round 4 | Round 7 | Verdict | Causes |
|---|---|---:|---|---:|---:|---:|---|---|
| Anti-Communist Sentiment | Status | **0** | 0 / 0 / 0 / 0 | 0 | 0 | 0.94 | Under | B G |
| Balkan Resources | Status | **0.95** | 0 / 0 / 1.9 / 0 | 0.95 | 0.83 | 0 | Under | A G |
| Bravado | Status | **0** | -2 / 0 / 0 / 0 | 0 | · | · | Under | C D |
| German Reinforcement Counterattack | Response | **0** | 0 / 0 / 0 / 0 | 0 | 0 | 0 | Under | B |
| Impero Italiano | Status | **0.24** | 0 / 0 / 0.48 / 0 | 0.24 | · | · | Under | A G |
| Mare Nostrum | Status | **0.71** | 0 / 0 / 1.43 / 0 | 0.71 | · | · | Under | A G |
| Monte Cassino | Response | **0** | 0 / 0 / 0 / 0 | 0 | 0 | · | Under | B H |
| Romanian Reinforcements | Response | **0** | 0 / 0 / 0 / 0 | 0 | 0.33 | · | Under | B |
| Skilled Pilots | Response | **0.23** | 0 / 0 / 0 / 0.46 | 0.23 | 0.3 | 0.33 | Under | I A |

### United States — average card 2.13, Build Army 20.35, Build Navy 0.44

| Card | Type | Keep | now / held / own / enemy | Seed 7 | Round 4 | Round 7 | Verdict | Causes |
|---|---|---:|---|---:|---:|---:|---|---|
| Aircraft Carriers | Status | **2.13** | - / 0 / 0 / 0 | 1 | · | · | Average by accident | E |
| American Volunteer Group Expands | Status | **0** | -1.73 / 0 / 0 / 0 | 0 | 4.55 | 0 | Under | C D |
| Amphibious Landings | Status | **1.94** | - / 0 / 0 / 0 | 1 | 1 | 1 | Average by accident | E |
| Flying Fortresse | Status | **0.45** | 0 / 0 / 0.91 / 0 | 0.45 | 0.6 | 0.68 | Under | A |
| Radar | Status | **0** | -2 / 0 / 0 / 0 | 0 | 0 | 0 | Under | B H D |
| Rosie the Riveter | Status | **10.88** | 0 / 0 / 21.76 / 0 | 11.67 | · | · | Over (vs the engines) | F |
| Superior Shipyards | Status | **0** | -0.56 / 0 / 0 / 0 | 0 | 3.65 | 0 | Under | A D |
| Wartime Production | Status | **19.45** | 19.35 / 0 / 0.21 / 0 | 19.45 | 0 | 0 | Phantom | D A |

**Causes:** A short payoff · B next turn only · C activation bug · D phantom play · E null = average · F quality
currency · G 5-step VP cap · H uniform enemy targets · I EW check stops. See the table above.

## Reproduce

`card_audit_out=<file.tsv>` (CardAudit.cs) prices every Status and Response card of every faction with the Hard seat
switches forced on, writes the table and `<file>.why.txt` (each card's trigger lines and the discard order), and quits.
Without `card_audit_turn` it runs at the opening discard; with `card_audit_turn=N` at the first Play step from game
turn N on (the game up to there is played by the cheap sim bot).

```sh
G="/c/Users/Huggles/Desktop/Godot/Godot_v4.7.1-stable_mono_win64_console.exe"
"$G" --headless --log-file <scratch>/a.log --path . -- cli=true sim=true json=true seed=42 decision_seed=1 \
  scenario=Scenario_Basic bot_pimc_threads=4 card_audit_out=<scratch>/audit.tsv [card_audit_turn=19] < /dev/null
```

About a minute a run. Restore `addons/godotsteam/win64/` afterwards (headless runs delete a tracked dll there).
