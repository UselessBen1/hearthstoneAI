using System;
using System.Windows;

namespace Hearthstone_Deck_Tracker.Windows
{
	public partial class OllamaResponseWindow : Window
	{
		private static OllamaResponseWindow? _instance;

		public OllamaResponseWindow()
		{
			InitializeComponent();
		}

		public static void ShowOrUpdate(string response, string meta)
		{
			if(!Config.Instance.OllamaShowResponseWindow)
				return;
			var dispatcher = Application.Current?.Dispatcher;
			if(dispatcher == null)
				return;
			dispatcher.BeginInvoke(new Action(() =>
			{
				if(_instance == null || !_instance.IsLoaded)
				{
					_instance = new OllamaResponseWindow();
					var owner = Application.Current?.MainWindow;
					if(owner != null && owner.IsVisible)
						_instance.Owner = owner;
					_instance.Show();
				}
				else if(!_instance.IsVisible)
				{
					_instance.Show();
				}

				_instance.UpdateResponse(response, meta);
			}));
		}

		private void UpdateResponse(string response, string meta)
		{
			MetaText.Text = meta ?? string.Empty;
			ResponseText.Text = response ?? string.Empty;
		}

		protected override void OnClosed(EventArgs e)
		{
			base.OnClosed(e);
			_instance = null;
		}
	}
}
