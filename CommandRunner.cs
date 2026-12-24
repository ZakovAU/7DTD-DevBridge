using Newtonsoft.Json.Linq;
using System;
using System.Collections;
using System.Collections.Generic;

namespace SevenDaysDevReload
{
	/// <summary>A command that can take several frames. It writes its result into the response</summary>
	internal delegate IEnumerator Command(JObject request, JObject response);

	internal static class CommandRunner
	{
		public static void Start(Command command, JObject request, Action<JObject> finish)
		{
			var response = new JObject();
			_ = ThreadManager.StartCoroutine(Run(command(request, response), ex => finish(ex == null ? response : new JObject { ["error"] = ex is CommandException ? ex.Message : ex.ToString() })));
		}

		/// <summary>Runs a coroutine including nested ones, and reports exceptions, which Unity would only log</summary>
		static IEnumerator Run(IEnumerator command, Action<Exception> done)
		{
			var stack = new Stack<IEnumerator>();
			stack.Push(command);
			while (stack.Count > 0)
			{
				object current;
				try
				{
					if (!stack.Peek().MoveNext())
					{
						_ = stack.Pop();
						continue;
					}
					current = stack.Peek().Current;
				}
				catch (Exception ex)
				{
					done(ex);
					yield break;
				}
				if (current is IEnumerator nested) stack.Push(nested);
				else yield return current;
			}
			done(null);
		}
	}

	/// <summary>An error that is explained by its message</summary>
	internal class CommandException : Exception
	{
		public CommandException(string message) : base(message) { }
	}
}
