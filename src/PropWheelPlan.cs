// PropWheelPlan.cs - Where a player wants things on the prop wheel.
//
// The wheel comes with its slices in a set order on three pages (PropWheel.Entries). On the F3
// menu's Prop Wheel tab a player can hide the ones they never use, put the rest in another order
// and move them to another page. This is that arrangement: one list in wheel order, each item with
// the page it is on and whether it is hidden. PropWheel draws its pages from it.
//
// It is the player's own. It changes nobody else's wheel, the server never hears of it, and it is
// kept beside their binds, in config/ModHub/MaxPractice/MaxPractice.Wheel.json. The file is only
// there once something has been changed, so a wheel nobody touched follows whatever a later
// version comes with.
//
// What the file does not mention (a slice added since, a new prop in the game) goes where it is by
// default. What this version does not know is left in the list, so it is still there for the
// version that does.

using System;
using System.Collections.Generic;
using System.IO;
using Newtonsoft.Json;
using UnityEngine;

namespace MaxPractice
{
    internal static class PropWheelPlan
    {
        /// <summary>
        /// The most items one page takes. The practice rinks are one item and usually two slices, and
        /// eleven slices is as many as still fit with their names whatever they are and in any order.
        /// </summary>
        internal const int PageLimit = 10;

        internal sealed class Item
        {
            /// <summary>What it is called in the file: see PropWheel.HomeOrder.</summary>
            public string Key;

            public int Page;
            public bool Hidden;
        }

        // Names as they read in the file. "hidden" and not "shown", so that leaving it out shows it.
        // Not for JsonUtility, which the mod's other files go through: it leaves out a list of a
        // mod's own classes without a word.
        private sealed class SavedItem
        {
            public string slice;
            public int page;
            public bool hidden;
        }

        private sealed class SavedPlan
        {
            public List<SavedItem> slices = new List<SavedItem>();
        }

        private static string FilePath => Path.Combine(MaxPracticeKeybindManager.MaxPracticeDir, "MaxPractice.Wheel.json");

        private static List<Item> _items;

        /// <summary>Everything that can be on the wheel, in wheel order, all pages in one list.</summary>
        internal static List<Item> Items
        {
            get
            {
                if (_items == null)
                {
                    _items = Read();
                    AddMissing();
                }
                return _items;
            }
        }

        // ------------------------------------------------------------------
        // Changes
        // ------------------------------------------------------------------

        /// <summary>Put an item on a page in front of another one there, or last on it with none given.</summary>
        internal static void Place(Item item, int page, Item before)
        {
            if (!CanBeOn(item, page) || item == before) return;

            _items.Remove(item);
            item.Page = page;
            int at = before != null ? _items.IndexOf(before) : -1;
            if (at >= 0) _items.Insert(at, item);
            else _items.Add(item);
            Save();
        }

        internal static void SetHidden(Item item, bool hidden)
        {
            if (item.Hidden == hidden || (!hidden && !HasRoom(item.Page))) return;
            item.Hidden = hidden;
            Save();
        }

        /// <summary>It is there already, it takes no room, or there is room for it.</summary>
        internal static bool CanBeOn(Item item, int page) => item.Page == page || item.Hidden || HasRoom(page);

        internal static bool HasRoom(int page)
        {
            int shown = 0;
            foreach (Item item in Items)
                if (item.Page == page && !item.Hidden && PropWheel.Knows(item)) shown++;
            return shown < PageLimit;
        }

        /// <summary>Back to how the wheel comes.</summary>
        internal static void Reset()
        {
            _items = null;
            try
            {
                if (File.Exists(FilePath)) File.Delete(FilePath);
            }
            catch (Exception e) { Debug.LogWarning("[MaxPractice] Could not delete the prop wheel's layout: " + e.Message); }
        }

        /// <summary>The game's props are only known once it has loaded them: give new ones their place.</summary>
        internal static void AddMissing()
        {
            if (_items == null) return;

            // Behind the nearest one that comes before it by default, as long as that is still on
            // the same page. Otherwise first on its page.
            var before = new List<Item>();
            foreach (KeyValuePair<string, int> home in PropWheel.HomeOrder())
            {
                Item item = _items.Find(i => i.Key == home.Key);
                if (item == null)
                {
                    item = new Item { Key = home.Key, Page = home.Value };
                    Item previous = before.FindLast(i => i.Page == home.Value);
                    int at = previous != null ? _items.IndexOf(previous) + 1 : _items.FindIndex(i => i.Page == home.Value);
                    if (at >= 0) _items.Insert(at, item);
                    else _items.Add(item);
                }
                before.Add(item);
            }
        }

        // ------------------------------------------------------------------
        // The file
        // ------------------------------------------------------------------

        private static List<Item> Read()
        {
            var items = new List<Item>();
            try
            {
                if (!File.Exists(FilePath)) return items;

                SavedPlan saved = JsonConvert.DeserializeObject<SavedPlan>(File.ReadAllText(FilePath));
                if (saved?.slices == null) return items;
                foreach (SavedItem entry in saved.slices)
                {
                    if (entry == null || string.IsNullOrEmpty(entry.slice) || items.Exists(i => i.Key == entry.slice)) continue;
                    items.Add(new Item
                    {
                        Key = entry.slice,
                        Page = Mathf.Clamp(entry.page, 1, PropWheel.PageCount) - 1,
                        Hidden = entry.hidden
                    });
                }
            }
            catch (Exception e)
            {
                Debug.LogWarning("[MaxPractice] Could not read the prop wheel's layout, so it is the default one: " + e.Message);
                items.Clear();
            }
            return items;
        }

        private static void Save()
        {
            var plan = new SavedPlan();
            foreach (Item item in _items)
                plan.slices.Add(new SavedItem { slice = item.Key, page = item.Page + 1, hidden = item.Hidden });

            try
            {
                Directory.CreateDirectory(MaxPracticeKeybindManager.MaxPracticeDir);
                MaxPracticeKeybindManager.AtomicWrite(FilePath, JsonConvert.SerializeObject(plan, Formatting.Indented));
            }
            catch (Exception e) { Debug.LogWarning("[MaxPractice] Could not save the prop wheel's layout: " + e.Message); }
        }
    }
}
