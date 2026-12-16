using DbAccessLibrary;
using DediBotWeb.Common._Constants;
using DediBotWeb.Common.Models;
using Discord;
using Discord.Interactions;
using Discord.WebSocket;

namespace DediBotWeb.Services
{
    public class DiscordService : IDiscordService
    {
        private readonly DiscordSocketClient _client;
        private readonly IPlayerRepo _dbDataAccess;
        private readonly List<SlashCommand> SlashCommands = [];
        private static List<GameInstanceInfo> GameInstanceInfos = []; // Save these in DB if we want to keep track of games when Dedi goes off/on-line?
        private const int DailyRewardAmount = 10000;
        private const int WeekendDailyRewardMultiplier = 2;

        public DiscordService(DiscordSocketClient client, IPlayerRepo dbDataAccess)
        {
            _client = client;
            _dbDataAccess = dbDataAccess;
            DefineSlashCommands();
        }

        public async Task Start()
        {
            _client.Log += Log_Async;

            await _client.LoginAsync(TokenType.Bot, "ur_bot_token_here");
            await _client.StartAsync();

            _client.SlashCommandExecuted += SlashCommandHandler;
            _client.InteractionCreated += ClientOnInteractionCreatedAsync;

            InteractionService _interactionService = new(_client.Rest);

            Discord.Rest.RestApplication appInfo = await _client.GetApplicationInfoAsync();
            Console.WriteLine($"APP ID: {appInfo.Id}");

            await this.BuildSlashCommands();
        }

        private static Task Log_Async(LogMessage log)
        {
            Console.WriteLine(log.Message);
            Console.WriteLine(log.ToString());
            return Task.CompletedTask;
        }

        #region SlashCommandMethods
        public async Task BuildSlashCommands()
        {
            if (SlashCommands.Count == 0)
            {
                Console.WriteLine("Could not create slash commands because there were none to add.");
                return;
            }

            Task.Delay(5000).Wait(); // Wait for discord client connection to be established before creating commands..

            // Delete to refresh the commands..
            foreach (SocketGuild? guild in _client.Guilds)
            {
                await guild.DeleteApplicationCommandsAsync();
            }

            foreach (SlashCommand slashCommand in SlashCommands)
            {
                var slashCommandInitiate = new SlashCommandBuilder()
                .WithName(slashCommand.Name)
                .WithDescription(slashCommand.Description);

                foreach (SlashCommand.AdditionOptions option in slashCommand.additionOptions)
                {
                    slashCommandInitiate.AddOption(option.Name, option.Type, option.Description, option.Required);
                }

                _client.Guilds.ToList().ForEach(guild =>
                {
                    guild.CreateApplicationCommandAsync(slashCommandInitiate.Build());
                });
            }

            Console.WriteLine("Commands have been created.");
        }

        private void DefineSlashCommands()
        {
            // Outputs the rules of Dedi..
            SlashCommand ruleCommand = new("dedirules", "Display the rules of Dedi.", true);
            SlashCommands.Add(ruleCommand);

            // Register the user..
            SlashCommand registerCommand = new("dediregister", "Register as a player.", true);
            SlashCommands.Add(registerCommand);

            // Daily command to claim points..
            SlashCommand dailyCommand = new("dedidaily", "Claim your daily 10000 points.", true);
            SlashCommands.Add(dailyCommand);

            // Look up your or someone else's stats..
            SlashCommand whoCommand = new("dediwho", "Look up your or someone else's stats.", true);
            whoCommand.AddOption("who", "The user to view.", ApplicationCommandOptionType.User, true);
            SlashCommands.Add(whoCommand);

            // Initiate the death dice game with an opponent..
            SlashCommand deathDiceCommand = new("dedi", "Challenge someone to a death dice.", true);
            deathDiceCommand.AddOption("opponent", "The user you wish to challenge.", ApplicationCommandOptionType.User, true);
            deathDiceCommand.AddOption("wager", "The wager & starting amount of the death dice.", ApplicationCommandOptionType.Number, true);
            SlashCommands.Add(deathDiceCommand);

            // Trade points with another user..
            SlashCommand tradeCommand = new("deditrade", "Trade points with another user.", true);
            tradeCommand.AddOption("tradepartner", "The user you wish to trade with.", ApplicationCommandOptionType.User, true);
            tradeCommand.AddOption("amount", "The amount of points you wish to trade.", ApplicationCommandOptionType.Integer, true);
            SlashCommands.Add(tradeCommand);

            // Bet on a game..
            SlashCommand betCommand = new("dedibet", "Bet on a game.", true);
            betCommand.AddOption("id", "The game ID.", ApplicationCommandOptionType.String, true);
            betCommand.AddOption("amount", "the amount you would like to bet.", ApplicationCommandOptionType.Integer, true);
            betCommand.AddOption("user", "the user you are betting to win.", ApplicationCommandOptionType.User, true);
            SlashCommands.Add(betCommand);

            // Display the top 10 ranking players..
            SlashCommand rankingCommand = new("dedirankings", "Display the top 10 ranking players.", true);
            SlashCommands.Add(rankingCommand);

        }

        private async Task SlashCommandHandler(SocketSlashCommand command)
        {
            switch (command.Data.Name)
            {
                case "dediregister":
                    await HandleRegister(command);
                    break;
                case "dedidaily":
                    await HandleDailyCommand(command);
                    break;
                case "dediwho":
                    await HandleWhoCommand(command);
                    break;
                case "dedi":
                    await HandleDeathDiceCommand(command);
                    break;
                case "dedirules":
                    await HandleRulesCommand(command);
                    break;
                case "deditrade":
                    await HandleTradeCommand(command);
                    break;
                case "dedirankings":
                    await HandleRankingCommand(command);
                    break;
                default:
                    await HandleUnknownCommand(command);
                    break;
            }
        }

        private async Task HandleRankingCommand(SocketSlashCommand command)
        {
            var topPlayers = await _dbDataAccess.GetTopPlayersAsync(10);

            string rankings = string.Join(Environment.NewLine, topPlayers.Select((player, index) => $"Rank #{index + 1} - {player.Username} - {player.WinRate}% - {player.Balance} points."));

            var builder = new ComponentBuilderV2().WithTextDisplay(rankings);

            await command.RespondAsync(components: builder.Build());
        }

        private async Task HandleTradeCommand(SocketSlashCommand command)
        {
            SocketSlashCommandDataOption tradePartnerOption = command.Data.Options.First(option => option.Name == "tradepartner");
            SocketSlashCommandDataOption amountOption = command.Data.Options.First(option => option.Name == "amount");

            SocketUser tradePartner = (SocketUser)tradePartnerOption.Value;
            int amount = Convert.ToInt32(amountOption.Value);

            if (amount <= 0)
            {
                await command.RespondAsync("You can only trade a positive amount of points.", ephemeral: true);
                return;
            }

            PlayerModel? sender = await _dbDataAccess.GetPlayerByDiscordIdAsync(command.User.Id);
            PlayerModel? recipient = await _dbDataAccess.GetPlayerByDiscordIdAsync(tradePartner.Id);

            if (sender is null || recipient is null)
            {
                await command.RespondAsync("One or both users are not registered.", ephemeral: true);
                return;
            }

            if (sender.Balance < amount)
            {
                await command.RespondAsync("You do not have enough points to make that trade.", ephemeral: true);
                return;
            }

            sender.Balance -= amount;
            recipient.Balance += amount;

            await _dbDataAccess.UpdatePlayerAsync(sender);
            await _dbDataAccess.UpdatePlayerAsync(recipient);

            string response = $"{command.User.Mention} traded {amount} points to {tradePartner.Username}.";
            Console.WriteLine(response);
            await command.RespondAsync(response);
        }

        private async Task HandleRulesCommand(SocketSlashCommand command)
        {
            await command.RespondAsync("Two players take turns rolling the previous number; if you roll a 1, you lose, and the winner gains the wager.", ephemeral: true);
        }

        private async Task HandleRegister(SocketSlashCommand command)
        {
            await _dbDataAccess.AddPlayerAsync(new PlayerModel() { DiscordId = command.User.Id, Balance = 25000, Username = command.User.Username });
            await command.RespondAsync("You have registered.", ephemeral: true);
        }

        private async Task HandleDailyCommand(SocketSlashCommand command)
        {
            PlayerModel? whoDbModel = await _dbDataAccess.GetPlayerByDiscordIdAsync(command.User.Id);
            if (whoDbModel is null)
            {
                await command.RespondAsync("You are not registered please use the /dediregister command.");
                return;
            }

            if (whoDbModel.DailyClaimedAt.Date == DateTime.Today)
            {
                await command.RespondAsync("You have already claimed your daily points today, come back tomorrow!", ephemeral: true);
            }
            else
            {
                int awardAmount = DailyRewardAmount;
                if ((DateTime.Now.DayOfWeek == DayOfWeek.Saturday) || (DateTime.Now.DayOfWeek == DayOfWeek.Sunday)) awardAmount *= WeekendDailyRewardMultiplier;

                whoDbModel.Balance += awardAmount;
                whoDbModel.DailyClaimedAt = DateTime.Today;
                await _dbDataAccess.UpdatePlayerAsync(whoDbModel);
                Console.WriteLine($"{command.User.Username} claimed their daily points.");
                await command.RespondAsync($"You have claimed your daily points of {awardAmount}, your balance is now {whoDbModel.Balance}", ephemeral: true);
            }
        }

        private async Task HandleWhoCommand(SocketSlashCommand command)
        {
            SocketUser who = (SocketUser)command.Data.Options.FirstOrDefault(x => x.Name == "who").Value;
            PlayerModel? whoDbModel = await _dbDataAccess.GetPlayerByDiscordIdAsync(who.Id);

            if (whoDbModel is null)
            {
                await command.RespondAsync("That user is not registered.");
                return;
            }

            bool isInline = true;
            var embed = new EmbedBuilder()
                .WithTitle($"Stats for {who.Username}")
                .AddField("Wins", whoDbModel.Wins, isInline)
                .AddField("Losses", whoDbModel.Losses, isInline)
                .AddField("Total Games Played", whoDbModel.TotalGamesPlayed, isInline)
                .AddField("Win Rate", $"{whoDbModel.WinRate}%", isInline)
                .AddField("Balance", whoDbModel.Balance, isInline)
                .WithThumbnailUrl(who.GetAvatarUrl() ?? who.GetDefaultAvatarUrl())
                .WithColor(Color.Default);

            await command.RespondAsync(embed: embed.Build());
        }

        private async Task HandleUnknownCommand(SocketSlashCommand command)
        {
            await command.RespondAsync("I'm not sure what you mean by that, please try again.");
        }

        private async Task HandleDeathDiceCommand(SocketSlashCommand command)
        {
            SocketUser? initialUser;
            SocketUser? challenegedUser;

            initialUser = command.User;
            challenegedUser = (SocketUser)command.Data.Options.FirstOrDefault(x => x.Name == "opponent").Value;

            if (initialUser is null || challenegedUser is null)
            {
                await command.RespondAsync("Something internal happened.. aborting.", ephemeral: true);
                return;
            }

            if (challenegedUser == initialUser)
            {
                await command.RespondAsync("You can't challenge yourself..", ephemeral: true);
                return;
            }

            double number = (double)command.Data.Options.FirstOrDefault(x => x.Name == "wager").Value;
            int wager = (int)number;

            if (wager < 0)
            {
                await command.RespondAsync("You can't wager a negative number..", ephemeral: true);
                return;
            }

            if (wager == 0 || wager == 1)
            {
                await command.RespondAsync("You can't wager between 1 and 2..", ephemeral: true);
                return;
            }

            GameInstanceInfo gameInfo = AddInstanceInfo(wager, initialUser, challenegedUser);
            PlayerModel? dbInitialUser = await _dbDataAccess.GetPlayerByDiscordIdAsync(initialUser.Id);
            PlayerModel? dbChallengedUser = await _dbDataAccess.GetPlayerByDiscordIdAsync(challenegedUser.Id);

            if (dbInitialUser is null || dbChallengedUser is null)
            {
                await command.RespondAsync("One or both users are not registered.", ephemeral: true);
                return;
            }

            if (dbInitialUser.Balance >= wager && dbChallengedUser.Balance >= wager)
            {
                var AcceptChallengeButton = new ButtonBuilder("Accept", customId: gameInfo.AcceptButtonID);
                var declineChallengeButton = new ButtonBuilder("Decline", customId: gameInfo.DeclineButtonID);
                var bettingButton = new ButtonBuilder("Bet", customId: gameInfo.BettingButtonID);

                var builder = new ComponentBuilderV2();
                builder
                .WithTextDisplay($"Game ID: {gameInfo.ID}")
                .WithTextDisplay($"{initialUser.Mention} has challenged {challenegedUser.Mention} to a death dice!")
                .WithTextDisplay($"Starting Number: {gameInfo.InitialNumber}")
                .WithActionRow([
                    AcceptChallengeButton, declineChallengeButton, bettingButton
                    ]);

                await command.RespondAsync(components: builder.Build());
            }
            else
            {
                await command.RespondAsync("One of the players does not have enough points to make that wager.", ephemeral: true);
                return;
            }
        }
        #endregion

        #region IteractionMethods
        private async Task ClientOnInteractionCreatedAsync(SocketInteraction arg)
        {
            switch (arg)
            {
                case SocketMessageComponent component:
                    await HandleMessageComponent(component);
                    break;
                case SocketModal modal:
                    await HandleModalComponent(modal);
                    break;
                default:
                    return;
            }
        }

        private async Task HandleModalComponent(SocketModal modal)
        {
            GameInstanceInfo? gameInfo = GameInstanceInfos.FirstOrDefault(i => i.ModalID == modal.Data.CustomId);
            //SocketUser user = modal.User;


            if (gameInfo is null)
            {
                await modal.RespondAsync("Could not find game, aborting..", ephemeral: true);
            }



        }

        private async Task HandleMessageComponent(SocketMessageComponent component)
        {
            string customId = component.Data.CustomId;
            Console.WriteLine($"{component.User.Id} clicked button..");
            Console.WriteLine($"Custom ID: {customId}");

            switch (GetAction(customId))
            {
                case "accept":
                    await HandleAccept(component, customId);
                    break;
                case "decline":
                    await HandleDecline(component, customId);
                    break;
                case "roll":
                    await HandleRoll(component, customId);
                    break;
                //case "bet":
                //    await HandleBet(component, customId);
                //    break;
                default:
                    await component.RespondAsync("Unknown interaction.", ephemeral: true);
                    break;
            }
        }

        //private async Task HandleBet(SocketMessageComponent component, string customId)
        //{
        //    SocketUser user = component.User;
        //    var userModel = await _dbDataAccess.GetPlayerByDiscordIdAsync(user.Id);

        //    var gameInfo = GameInstanceInfos.Where(i => i.BettingButtonID == customId).FirstOrDefault();

        //    var optionsList = new List<SelectMenuOptionBuilder>();
        //    optionsList.Add(new SelectMenuOptionBuilder { Label = $"{gameInfo.InitialChallenger.Username}", Value = $"{gameInfo.InitialChallenger.Id}" });
        //    optionsList.Add(new SelectMenuOptionBuilder { Label = $"{gameInfo.ChallengedUser.Username}", Value = $"{gameInfo.ChallengedUser.Id}" });

        //    var mb = new ModalBuilder()
        //    .WithTitle("Place your bets!")
        //    .WithCustomId(gameInfo.ModalID)
        //    .AddSelectMenu("Select a user to bet on", "bet_user_select", options: optionsList)
        //    .AddTextInput("Bet amount", "bet_amount", placeholder: "5000", style: TextInputStyle.Short);

        //    await component.RespondWithModalAsync(mb.Build());
        //}

        private async Task HandleRoll(SocketMessageComponent component, string customId)
        {
            GameInstanceInfo? gameInfo = GameInstanceInfos.FirstOrDefault(game => $"roll-{game.ID}" == customId);

            if (gameInfo is null)
            {
                await component.RespondAsync("Could not find the game.", ephemeral: true);
                return;
            }

            if (component.User.Id != gameInfo.InitialChallenger.Id && component.User.Id != gameInfo.ChallengedUser.Id)
            {
                await component.RespondAsync("You're not that guy pal, you're not that guy.", ephemeral: true);
                return;
            }

            if (component.User.Id != gameInfo.WhoRollsNext.Id)
            {
                await component.RespondAsync("It is not your turn.", ephemeral: true);
                return;
            }

            gameInfo.AddRollHistory(gameInfo.RollHistory.Last().RolledNumber, component.User.Id);

            await component.UpdateAsync(message =>
            {
                message.Components = BuildComponentUnsafe(gameInfo).Build();
            });
        }

        private static async Task HandleDecline(SocketMessageComponent component, string customId)
        {
            var gameInfo = GameInstanceInfos.FirstOrDefault(i => i.DeclineButtonID == customId);

            if (component.User.Id != gameInfo.ChallengedUser.Id)
            {
                await component.RespondAsync("You are not playing.", ephemeral: true);
                return;
            }

            var builder = new ComponentBuilderV2();
            builder.WithTextDisplay($"{gameInfo.ChallengedUser.Mention} declined the duel.");
            GameInstanceInfos.Remove(gameInfo);

            // Update the component..
            await component.UpdateAsync(x =>
            {
                x.Components = builder.Build();
            });
        }

        private async Task HandleAccept(SocketMessageComponent component, string customId)
        {
            GameInstanceInfo? gameInfo = GameInstanceInfos.FirstOrDefault(i => i.AcceptButtonID == customId);
            if (component.User.Id != gameInfo.ChallengedUser.Id)
            {
                await component.RespondAsync("You are not playing.", ephemeral: true);
                return;
            }

            PlayerModel challengerModel = _dbDataAccess.GetPlayerByDiscordIdAsync(gameInfo.InitialChallenger.Id).Result;
            PlayerModel challengedUserModel = _dbDataAccess.GetPlayerByDiscordIdAsync(gameInfo.ChallengedUser.Id).Result;
            List<PlayerModel> players = new() { challengerModel, challengedUserModel };

            gameInfo.SetState(GameState.InProgress);
            CollectWagerFromPlayers(players, gameInfo);
            gameInfo.AddRollHistory(gameInfo.InitialNumber, component.User.Id);

            // Update the component..
            await component.UpdateAsync(x =>
            {
                x.Components = BuildComponentUnsafe(gameInfo).Build();
            });
        }

        public ComponentBuilderV2 BuildComponentUnsafe(GameInstanceInfo gameInfo)
        {
            var builder = new ComponentBuilderV2();

            builder.WithTextDisplay($"Starting Number: {gameInfo.InitialNumber}");

            SocketUser rolledUser = GetRolledUser(gameInfo);
            SocketUser whoRollsNext = gameInfo.WhoRollsNext;

            var losingRoll = GetLosingRoll(gameInfo);
            if (losingRoll is not null)
            {
                BuildCompletedGame(builder, gameInfo, rolledUser, whoRollsNext);
            }
            else
            {
                BuildOngoingGame(builder, gameInfo, rolledUser, whoRollsNext);
            }

            return builder;
        }

        private void BuildCompletedGame(ComponentBuilderV2 builder, GameInstanceInfo gameInfo, SocketUser rolledUser, SocketUser whoRollsNext)
        {
            PlayerModel winnerDbInfo = new();
            PlayerModel loserDbInfo = new();

            foreach (var roll in gameInfo.RollHistory)
            {
                var mention = GetMention(gameInfo, roll.WhoRolled);

                if (roll.IsWinningRoll)
                {
                    gameInfo.SetState(GameState.Completed);

                    builder.WithTextDisplay($"{mention} rolled a 1.");

                    (winnerDbInfo, loserDbInfo) = UpdateGameStats(gameInfo, roll.WhoRolled);
                }
                else
                {
                    builder.WithTextDisplay($"{mention} rolled a {roll.RolledNumber}.");
                }
            }

            builder
                .WithTextDisplay($"{rolledUser.Mention} lost.")
                .WithTextDisplay($"{rolledUser.Mention} now has {loserDbInfo.Balance} points.")
                .WithTextDisplay($"{whoRollsNext.Mention} now has {winnerDbInfo.Balance} points.");

            GameInstanceInfos.Remove(gameInfo);
        }

        private void BuildOngoingGame(ComponentBuilderV2 builder, GameInstanceInfo gameInfo, SocketUser rolledUser, SocketUser whoRollsNext)
        {
            builder
                .WithTextDisplay($"{rolledUser.Mention} rolled a {gameInfo.RollHistory.LastOrDefault().RolledNumber}")
                .WithTextDisplay($"{whoRollsNext.Mention}'s turn.")
                .WithActionRow([
                    new ButtonBuilder("Roll", customId: $"roll-{gameInfo.ID}")
                ]);
        }
        private (PlayerModel Winner, PlayerModel Loser) UpdateGameStats(GameInstanceInfo gameInfo, ulong loserId)
        {
            ulong winnerId = gameInfo.InitialChallenger.Id == loserId ? gameInfo.ChallengedUser.Id : gameInfo.InitialChallenger.Id;

            var winner = _dbDataAccess.GetPlayerByDiscordIdAsync(winnerId).Result;
            var loser = _dbDataAccess.GetPlayerByDiscordIdAsync(loserId).Result;

            winner = UpdatePlayerStats(winner, gameInfo, didWin: true);
            loser = UpdatePlayerStats(loser, gameInfo, didWin: false);

            _dbDataAccess.UpdatePlayerAsync(winner);
            _dbDataAccess.UpdatePlayerAsync(loser);

            return (winner, loser);
        }

        #endregion

        #region HelperMethods

        private void CollectWagerFromPlayers(List<PlayerModel> players, GameInstanceInfo gameInfo)
        {
            var wager = gameInfo.InitialNumber;
            foreach (PlayerModel player in players)
            {
                player.Balance -= wager;
                gameInfo.AddPotentialWinnings(wager);
                _dbDataAccess.UpdatePlayerAsync(player);
            }
        }

        private PlayerModel UpdatePlayerStats(PlayerModel player, GameInstanceInfo gameInfo, bool didWin)
        {
            if (didWin)
            {
                player.Wins++;
                player.Balance += gameInfo.PotentialWinnings;
            }
            else
            {
                player.Losses++;
            }
            return player;
        }

        public GameInstanceInfo AddInstanceInfo(int startingNumber, SocketUser initialChallenger, SocketUser challengedUser)
        {
            GameInstanceInfos.Add(new GameInstanceInfo(startingNumber, initialChallenger, challengedUser));
            return GameInstanceInfos.Last();
        }
        private SocketUser GetRolledUser(GameInstanceInfo gameInfo)
        {
            return gameInfo.WhoRollsNext == gameInfo.InitialChallenger ? gameInfo.ChallengedUser : gameInfo.InitialChallenger;
        }

        public async Task SetStatus(UserStatus status)
        {
            await _client.SetStatusAsync(status);
            Console.WriteLine($"Status: {_client.Status}");
        }

        private string GetAction(string customId)
        {
            return customId.Split('-')[0];
        }
        public UserStatus GetStatus()
        {
            return _client.Status;
        }

        private string GetMention(GameInstanceInfo gameInfo, ulong userId)
        {
            if (userId == gameInfo.InitialChallenger.Id)
                return gameInfo.InitialChallenger.Mention;

            if (userId == gameInfo.ChallengedUser.Id)
                return gameInfo.ChallengedUser.Mention;

            return $"<@{userId}>";
        }

        private Roll? GetLosingRoll(GameInstanceInfo gameInfo)
        {
            return gameInfo.RollHistory.FirstOrDefault(x => x.RolledNumber == 1);
        }
        #endregion
    }
}
