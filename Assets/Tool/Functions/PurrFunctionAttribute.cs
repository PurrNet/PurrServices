using System;

namespace PurrNet.Functions
{
    /// <summary>
    /// Marks a static method as a function games call by <see cref="name"/>. Its first parameter is a
    /// <see cref="FunctionContext"/>; a second one, if any, receives the call's arguments (any JSON type). It returns its
    /// result (any JSON value), or a <c>Task</c> of it, or nothing. Throw <see cref="FunctionError"/> to refuse a call
    /// with a code the game sees.
    /// <code>
    /// [PurrFunction("claimDailyReward", timeoutMs = 3000)]
    /// public static async Task&lt;RewardResult&gt; Claim(FunctionContext ctx) { ... }
    /// </code>
    /// The bounds are what the deploy sets in the backend's registry; left at 0, the backend's defaults apply.
    /// </summary>
    [AttributeUsage(AttributeTargets.Method, AllowMultiple = false)]
    public sealed class PurrFunctionAttribute : Attribute
    {
        public PurrFunctionAttribute(string name) => this.name = name;

        /// <summary>How games call it: 1-64 letters, digits and _, starting with a letter.</summary>
        public string name { get; }

        /// <summary>
        /// Who may call it: <see cref="FunctionCallers.Players"/> (the default) from the game,
        /// <see cref="FunctionCallers.Servers"/> only from the project's game servers with the secret key (what a player
        /// must never trigger, such as rewards for a match result), or <see cref="FunctionCallers.Any"/>. To anyone else
        /// the backend says the function is not there, and this endpoint refuses such a call too.
        /// </summary>
        public FunctionCallers callers { get; set; }

        /// <summary>How long the backend waits for the answer (100 to 15000 ms). 0: the backend's default (5000).</summary>
        public int timeoutMs { get; set; }

        /// <summary>The largest arguments a game may send, as JSON bytes (up to 65536). 0: the default (16384).</summary>
        public int argsMaxBytes { get; set; }

        /// <summary>The largest result, as JSON bytes (up to 262144). 0: the default (65536).</summary>
        public int resultMaxBytes { get; set; }

        /// <summary>How often one player may call it per minute (1 to 600). 0: the default (60).</summary>
        public int callsPerPlayerPerMinute { get; set; }
    }

    /// <summary>Who may call a function (<see cref="PurrFunctionAttribute.callers"/>).</summary>
    public enum FunctionCallers
    {
        /// <summary>Signed-in players, from the game. The default.</summary>
        Players,
        /// <summary>Only the project's game servers, with the secret key.</summary>
        Servers,
        /// <summary>Both.</summary>
        Any,
    }

    /// <summary>Who called this time (<see cref="FunctionContext.caller"/>).</summary>
    public enum FunctionCaller
    {
        /// <summary>A signed-in player, for themself.</summary>
        Player,
        /// <summary>A game server with the project's secret key, for the player it named or for none.</summary>
        Server,
    }
}
