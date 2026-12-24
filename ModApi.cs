using HarmonyLib;

namespace SevenDaysDevReload
{
	public class ModApi : IModApi
	{
		public void InitMod(Mod _modInstance)
		{
			new Harmony("SevenDaysDevReload").PatchAll(typeof(ModApi).Assembly);
			XmlChanges.SetAllLoaded();
			ModEvents.GameStarting.RegisterHandler(OnGameStarting);
			ModEvents.GameShutdown.RegisterHandler(OnGameShutdown);
			Bridge.Start();
		}

		static void OnGameStarting(ref ModEvents.SGameStartingData _data) => XmlChanges.SetAllLoaded();

		static void OnGameShutdown(ref ModEvents.SGameShutdownData _data) => Bridge.Stop();
	}
}
