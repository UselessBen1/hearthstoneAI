using System.Collections.Generic;
using System.Linq;
using HearthDb.Enums;

namespace Hearthstone_Deck_Tracker.API
{
	public class ChoiceOptionsInfo
	{
		public int ChoiceId { get; }
		public ChoiceType ChoiceType { get; }
		public int SourceEntityId { get; }
		public List<int> OfferedEntityIds { get; }

		public ChoiceOptionsInfo(int choiceId, ChoiceType choiceType, int sourceEntityId, IEnumerable<int> offeredEntityIds)
		{
			ChoiceId = choiceId;
			ChoiceType = choiceType;
			SourceEntityId = sourceEntityId;
			OfferedEntityIds = offeredEntityIds?.ToList() ?? new List<int>();
		}
	}

	public class ChoiceChosenInfo : ChoiceOptionsInfo
	{
		public List<int> ChosenEntityIds { get; }

		public ChoiceChosenInfo(
			int choiceId,
			ChoiceType choiceType,
			int sourceEntityId,
			IEnumerable<int> offeredEntityIds,
			IEnumerable<int> chosenEntityIds
		) : base(choiceId, choiceType, sourceEntityId, offeredEntityIds)
		{
			ChosenEntityIds = chosenEntityIds?.ToList() ?? new List<int>();
		}
	}
}
