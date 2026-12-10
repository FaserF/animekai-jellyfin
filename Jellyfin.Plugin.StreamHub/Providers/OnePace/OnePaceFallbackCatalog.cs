using System.Collections.Generic;

namespace Jellyfin.Plugin.StreamHub.Providers.OnePace;

/// <summary>
/// Bundled fallback catalog for One Pace when onepace.net is unreachable.
/// </summary>
internal static class OnePaceFallbackCatalog
{
    internal static List<OnePaceArc> GetCatalog()
    {
        return new List<OnePaceArc>
        {
            new("romance-dawn", "Romance Dawn", false, "1-7", "Luffy sets out on his journey to become King of the Pirates.", null,
                new List<OnePaceEpisode>
                {
                    new(1, "I'm Luffy! The Man Who Will Become the Pirate King!", "Luffy meets Koby and encounters Alvida.", "1", null, new List<OnePaceVideoSource> { new(OnePaceLanguage.Sub, OnePaceCut.Normal, 1080, "p_romance_01") }),
                    new(2, "The Great Swordsman Appears! Pirate Hunter Roronoa Zoro", "Luffy arrives in Shells Town to recruit Zoro.", "2-4", null, new List<OnePaceVideoSource> { new(OnePaceLanguage.Sub, OnePaceCut.Normal, 1080, "p_romance_02") }),
                    new(3, "Morgan vs. Luffy! Who Is the Mysterious Beautiful Girl?", "Luffy and Zoro battle Captain Morgan.", "5-7", null, new List<OnePaceVideoSource> { new(OnePaceLanguage.Sub, OnePaceCut.Normal, 1080, "p_romance_03") })
                }),
            new("orange-town", "Orange Town", false, "8-21", "The Straw Hats face Buggy the Star Clown.", null,
                new List<OnePaceEpisode>
                {
                    new(1, "The Thief Girl and the Star Clown", "Luffy meets Nami and encounters Buggy's crew.", "8-11", null, new List<OnePaceVideoSource> { new(OnePaceLanguage.Sub, OnePaceCut.Normal, 1080, "p_orange_01") }),
                    new(2, "Zoro vs. Cabaji and the Treasure of the Town", "Zoro battles Cabaji.", "12-16", null, new List<OnePaceVideoSource> { new(OnePaceLanguage.Sub, OnePaceCut.Normal, 1080, "p_orange_02") })
                }),
            new("syrup-village", "Syrup Village", false, "22-41", "Luffy recruits Usopp and acquires the Going Merry.", null,
                new List<OnePaceEpisode>
                {
                    new(1, "The Man Who Tells Lies - Usopp", "Luffy arrives in Syrup Village and meets Usopp.", "22-27", null, new List<OnePaceVideoSource> { new(OnePaceLanguage.Sub, OnePaceCut.Normal, 1080, "p_syrup_01") }),
                    new(2, "Captain Kuro's True Form! Luffy Fights Back", "Kuro reveals his plan; the battle for the village begins.", "28-33", null, new List<OnePaceVideoSource> { new(OnePaceLanguage.Sub, OnePaceCut.Normal, 1080, "p_syrup_02") }),
                    new(3, "Goodbye to the Hometown - The Courageous Vow of the Pirate Ship", "The Going Merry sets sail with its new crew.", "34-41", null, new List<OnePaceVideoSource> { new(OnePaceLanguage.Sub, OnePaceCut.Normal, 1080, "p_syrup_03") })
                }),
            new("baratie", "Baratie", false, "42-68", "Sanji joins the crew at the sea restaurant Baratie.", null,
                new List<OnePaceEpisode>
                {
                    new(1, "The Ocean Restaurant", "The Straw Hats arrive at Baratie.", "42-45", null, new List<OnePaceVideoSource> { new(OnePaceLanguage.Sub, OnePaceCut.Normal, 1080, "p_baratie_01") }),
                    new(2, "The Strongest Sea Cook! Sanji of the Baratie!", "Don Krieg's fleet arrives; Sanji's past is revealed.", "46-54", null, new List<OnePaceVideoSource> { new(OnePaceLanguage.Sub, OnePaceCut.Normal, 1080, "p_baratie_02") }),
                    new(3, "Hawk-Eye Mihawk! The Great Swordsman and the Pirate Hunter Face Off", "Zoro duels Dracule Mihawk.", "55-68", null, new List<OnePaceVideoSource> { new(OnePaceLanguage.Sub, OnePaceCut.Normal, 1080, "p_baratie_03") })
                }),
            new("arlong-park", "Arlong Park", false, "69-95", "The Straw Hats battle the Arlong Pirates to free Nami and Cocoyasi Village.", null,
                new List<OnePaceEpisode>
                {
                    new(1, "Cocoyasi Village and the Fish-men", "Luffy pursues Nami to the Conomi Islands.", "69-72", null, new List<OnePaceVideoSource> { new(OnePaceLanguage.Sub, OnePaceCut.Normal, 1080, "p_arlong_01") }),
                    new(2, "Nami's Betrayal! The Straw Hats Face Danger!", "Nami's history with Arlong Park is revealed.", "73-82", null, new List<OnePaceVideoSource> { new(OnePaceLanguage.Sub, OnePaceCut.Normal, 1080, "p_arlong_02") }),
                    new(3, "Luffy's Decisive Battle! The Final Sea", "Luffy destroys Arlong Park.", "83-95", null, new List<OnePaceVideoSource> { new(OnePaceLanguage.Sub, OnePaceCut.Normal, 1080, "p_arlong_03") })
                }),
            new("loguetown", "Loguetown", false, "96-100", "The crew visits Loguetown, the town where the Pirate King was born and executed.", null,
                new List<OnePaceEpisode>
                {
                    new(1, "Departure! The Sea of Dreams - The Grand Line", "The Straw Hats reach Loguetown and head to the Grand Line.", "96-100", null, new List<OnePaceVideoSource> { new(OnePaceLanguage.Sub, OnePaceCut.Normal, 1080, "p_loguetown_01") })
                }),
            new("whiskey-peak", "Whisky Peak", false, "106-114", "The crew arrives at Whisky Peak, an island that warmly welcomes pirates.", null,
                new List<OnePaceEpisode>
                {
                    new(1, "Zoro vs. Baroque Works", "Zoro discovers the townspeople are bounty hunters.", "106-114", null, new List<OnePaceVideoSource> { new(OnePaceLanguage.Sub, OnePaceCut.Normal, 1080, "p_whisky_01") })
                }),
            new("little-garden", "Little Garden", false, "115-129", "The Straw Hats land on a prehistoric island where two giants have been dueling for a century.", null,
                new List<OnePaceEpisode>
                {
                    new(1, "Giants' Battle! The Two Giants' Duel", "Dorry and Brogy's century-long duel continues on Little Garden.", "115-129", null, new List<OnePaceVideoSource> { new(OnePaceLanguage.Sub, OnePaceCut.Normal, 1080, "p_littlegarden_01") })
                }),
            new("drum-island", "Drum Island", false, "130-154", "Nami falls ill and the crew travels to Drum Island to find a doctor, where they meet Tony Tony Chopper.", null,
                new List<OnePaceEpisode>
                {
                    new(1, "Hiruluk's Cherry Blossoms and Inherited Will", "Luffy and Sanji climb Drum Rockies to find Dr. Kureha.", "130-141", null, new List<OnePaceVideoSource> { new(OnePaceLanguage.Sub, OnePaceCut.Normal, 1080, "p_drum_01") }),
                    new(2, "Farewell, Drum Island! I'm Going Out to Sea!", "Chopper joins the Straw Hats.", "142-154", null, new List<OnePaceVideoSource> { new(OnePaceLanguage.Sub, OnePaceCut.Normal, 1080, "p_drum_02") })
                }),
            new("arabasta", "Arabasta", false, "155-217", "The Straw Hats arrive in Arabasta to stop the treacherous Crocodile and save Princess Vivi's kingdom.", null,
                new List<OnePaceEpisode>
                {
                    new(1, "Enter the Desert Pirates! The Men Who Live Freely", "Arriving in Arabasta; the crew enters Nanohana.", "155-167", null, new List<OnePaceVideoSource> { new(OnePaceLanguage.Sub, OnePaceCut.Normal, 1080, "p_arabasta_01") }),
                    new(2, "Alabasta's Hero and a Ballerina on Deck", "The crew traverses the desert toward Alubarna.", "168-183", null, new List<OnePaceVideoSource> { new(OnePaceLanguage.Sub, OnePaceCut.Normal, 1080, "p_arabasta_02") }),
                    new(3, "The Battle of Alubarna!", "The final showdown: Luffy vs. Crocodile.", "184-217", null, new List<OnePaceVideoSource> { new(OnePaceLanguage.Sub, OnePaceCut.Normal, 1080, "p_arabasta_03") })
                }),
            new("jaya", "Jaya", false, "218-236", "The crew visits Mock Town on Jaya and meets the infamous Blackbeard.", null,
                new List<OnePaceEpisode>
                {
                    new(1, "The Knock-Up Stream", "Luffy meets Blackbeard at Mock Town; the crew prepares to reach Skypiea.", "218-236", null, new List<OnePaceVideoSource> { new(OnePaceLanguage.Sub, OnePaceCut.Normal, 1080, "p_jaya_01") })
                }),
            new("skypiea", "Skypiea", false, "237-302", "The Straw Hats reach the sky island of Skypiea and battle the self-proclaimed god Enel.", null,
                new List<OnePaceEpisode>
                {
                    new(1, "Godland Skypiea! The Angels of the Cloud Beach", "The crew arrives at Skypiea and explores Cloud Beach.", "237-255", null, new List<OnePaceVideoSource> { new(OnePaceLanguage.Sub, OnePaceCut.Normal, 1080, "p_skypiea_01") }),
                    new(2, "Shandia's Ambush! Wyper's Determination", "The Shandia warriors attack; Wyper confronts Enel's priests.", "256-278", null, new List<OnePaceVideoSource> { new(OnePaceLanguage.Sub, OnePaceCut.Normal, 1080, "p_skypiea_02") }),
                    new(3, "Luffy vs. the God of Skypiea!", "Luffy battles Enel on the Maxim ark.", "279-302", null, new List<OnePaceVideoSource> { new(OnePaceLanguage.Sub, OnePaceCut.Normal, 1080, "p_skypiea_03") })
                }),
            new("water-seven", "Water Seven", false, "322-374", "The crew visits the aquatic city of Water Seven, where Robin mysteriously leaves.", null,
                new List<OnePaceEpisode>
                {
                    new(1, "The City of Water, Water Seven!", "The crew arrives at Water Seven; Going Merry is declared beyond repair.", "322-340", null, new List<OnePaceVideoSource> { new(OnePaceLanguage.Sub, OnePaceCut.Normal, 1080, "p_water7_01") }),
                    new(2, "Robin Disappeared! The Seventh Member's Secret", "Robin abandons the crew; the Galley-La frame-up is revealed.", "341-357", null, new List<OnePaceVideoSource> { new(OnePaceLanguage.Sub, OnePaceCut.Normal, 1080, "p_water7_02") }),
                    new(3, "The Sea Train Commotion and the SP Enies Lobby Assault", "Luffy and crew board Puffing Tom to rescue Robin.", "358-374", null, new List<OnePaceVideoSource> { new(OnePaceLanguage.Sub, OnePaceCut.Normal, 1080, "p_water7_03") })
                }),
            new("enies-lobby", "Enies Lobby", false, "375-430", "The Straw Hats storm the World Government stronghold to rescue Nico Robin.", null,
                new List<OnePaceEpisode>
                {
                    new(1, "Luffy's Big Leap! Assault on Enies Lobby!", "The crew storms the Gates of Justice.", "375-391", null, new List<OnePaceVideoSource> { new(OnePaceLanguage.Sub, OnePaceCut.Normal, 1080, "p_enies_01") }),
                    new(2, "Robin's Past! The Girl Who Survived the Ohara Annihilation", "Robin's backstory on Ohara is revealed.", "392-406", null, new List<OnePaceVideoSource> { new(OnePaceLanguage.Sub, OnePaceCut.Normal, 1080, "p_enies_02") }),
                    new(3, "Gear Second and Third! Luffy vs. Lucci!", "Luffy fights Rob Lucci in his ultimate forms.", "407-430", null, new List<OnePaceVideoSource> { new(OnePaceLanguage.Sub, OnePaceCut.Normal, 1080, "p_enies_03") })
                }),
            new("post-enies-lobby", "Post-Enies Lobby", false, "431-441", "The crew mourns the Going Merry and welcomes the Thousand Sunny.", null,
                new List<OnePaceEpisode>
                {
                    new(1, "The Crew's Whereabouts! The Weatheria Report", "Farewell to the Going Merry; the Thousand Sunny sets sail.", "431-441", null, new List<OnePaceVideoSource> { new(OnePaceLanguage.Sub, OnePaceCut.Normal, 1080, "p_postenies_01") })
                }),
            new("thriller-bark", "Thriller Bark", false, "442-489", "The Straw Hats encounter Gecko Moria on the mysterious ghost island Thriller Bark.", null,
                new List<OnePaceEpisode>
                {
                    new(1, "The Mysterious Skeleton Floating in the Fog!", "Brook joins the crew; Thriller Bark is revealed.", "442-455", null, new List<OnePaceVideoSource> { new(OnePaceLanguage.Sub, OnePaceCut.Normal, 1080, "p_thriller_01") }),
                    new(2, "Noro Noro Beam vs. the Invulnerable Luffy", "Moria steals the crew's shadows; zombie battles erupt.", "456-476", null, new List<OnePaceVideoSource> { new(OnePaceLanguage.Sub, OnePaceCut.Normal, 1080, "p_thriller_02") }),
                    new(3, "Shadow Asgard! Luffy Defeats Moria!", "Luffy uses Gear Third to defeat Oars and Moria.", "477-489", null, new List<OnePaceVideoSource> { new(OnePaceLanguage.Sub, OnePaceCut.Normal, 1080, "p_thriller_03") })
                }),
            new("sabaody-archipelago", "Sabaody Archipelago", false, "490-513", "The crew reaches the Sabaody Archipelago near the Red Line but is overwhelmed by an Admiral.", null,
                new List<OnePaceEpisode>
                {
                    new(1, "The 11 Supernovas and the Celestial Dragons", "The crew meets the Eleven Supernovas; a confrontation with Celestial Dragons.", "490-500", null, new List<OnePaceVideoSource> { new(OnePaceLanguage.Sub, OnePaceCut.Normal, 1080, "p_sabaody_01") }),
                    new(2, "The Admiral's Power! Kizaru's Targeted Pirates", "Admiral Kizaru and the Pacifistas overwhelm the crew; Bartholomew Kuma scatters them.", "501-513", null, new List<OnePaceVideoSource> { new(OnePaceLanguage.Sub, OnePaceCut.Normal, 1080, "p_sabaody_02") })
                }),
            new("amazon-lily", "Amazon Lily", false, "514-524", "Luffy washes up on Amazon Lily, an island of Kuja warrior women, and meets Boa Hancock.", null,
                new List<OnePaceEpisode>
                {
                    new(1, "Luffy and the Snake Princess", "Luffy meets Boa Hancock on Amazon Lily.", "514-524", null, new List<OnePaceVideoSource> { new(OnePaceLanguage.Sub, OnePaceCut.Normal, 1080, "p_amazonlily_01") })
                }),
            new("impel-down", "Impel Down", false, "525-549", "Luffy infiltrates the underwater prison Impel Down to rescue his brother Ace.", null,
                new List<OnePaceEpisode>
                {
                    new(1, "Break Through the Hard Shell! Luffy vs. Magellan", "Luffy and Hancock infiltrate Impel Down; Luffy battles Magellan.", "525-537", null, new List<OnePaceVideoSource> { new(OnePaceLanguage.Sub, OnePaceCut.Normal, 1080, "p_impel_01") }),
                    new(2, "Ace's Execution Begins! Luffy's Big Escape from Impel Down", "Luffy forms an alliance and escapes Impel Down with an army.", "538-549", null, new List<OnePaceVideoSource> { new(OnePaceLanguage.Sub, OnePaceCut.Normal, 1080, "p_impel_02") })
                }),
            new("marineford", "Marineford", false, "550-580", "The Summit War of Marineford — Whitebeard's fleet vs. the entire Marine force to save Ace.", null,
                new List<OnePaceEpisode>
                {
                    new(1, "The Strongest Military Force Assembles! Marineford War Begins", "Whitebeard's fleet arrives at Marineford; the war begins.", "550-562", null, new List<OnePaceVideoSource> { new(OnePaceLanguage.Sub, OnePaceCut.Normal, 1080, "p_ford_01") }),
                    new(2, "Whitebeard's True Power! The Giant Battle at the Center of the World", "Ace is freed; Whitebeard is mortally wounded.", "563-574", null, new List<OnePaceVideoSource> { new(OnePaceLanguage.Sub, OnePaceCut.Normal, 1080, "p_ford_02") }),
                    new(3, "Shanks Appears! The Red-Hair Ends the War", "Ace and Whitebeard die; Shanks arrives to stop the war.", "575-580", null, new List<OnePaceVideoSource> { new(OnePaceLanguage.Sub, OnePaceCut.Normal, 1080, "p_ford_03") })
                }),
            new("post-war", "Post-War", false, "581-597", "Luffy recovers from the trauma of Marineford and trains with Rayleigh for two years.", null,
                new List<OnePaceEpisode>
                {
                    new(1, "Luffy's Training Begins - 2 Years from Now at the Same Place!", "Luffy trains under Rayleigh; the crew splits up for two years.", "581-597", null, new List<OnePaceVideoSource> { new(OnePaceLanguage.Sub, OnePaceCut.Normal, 1080, "p_postwar_01") })
                }),
            new("fishman-island", "Fish-Man Island", false, "598-653", "The reunited crew dives to Fish-Man Island and battles the New Fish-Man Pirates.", null,
                new List<OnePaceEpisode>
                {
                    new(1, "The Ryugu Palace! Dark History! Tiger vs. the World!", "The crew explores Fish-Man Island and learns its history.", "598-624", null, new List<OnePaceVideoSource> { new(OnePaceLanguage.Sub, OnePaceCut.Normal, 1080, "p_fishman_01") }),
                    new(2, "Noah Closing In! Luffy vs. Hody in the Sea!", "Luffy battles Hody Jones; the ship Noah is stopped.", "625-653", null, new List<OnePaceVideoSource> { new(OnePaceLanguage.Sub, OnePaceCut.Normal, 1080, "p_fishman_02") })
                }),
            new("punk-hazard", "Punk Hazard", false, "654-699", "The crew enters the New World and investigates the dangerous Punk Hazard island.", null,
                new List<OnePaceEpisode>
                {
                    new(1, "A Burning Island — Punk Hazard!", "The crew arrives at the split fire-and-ice island.", "654-668", null, new List<OnePaceVideoSource> { new(OnePaceLanguage.Sub, OnePaceCut.Normal, 1080, "p_punk_01") }),
                    new(2, "Caeser Clown and the Deadly Gas - Shinokuni", "Caesar Clown unleashes poison gas; Law makes his move.", "669-699", null, new List<OnePaceVideoSource> { new(OnePaceLanguage.Sub, OnePaceCut.Normal, 1080, "p_punk_02") })
                }),
            new("dressrosa", "Dressrosa", false, "700-801", "The crew battles Donquixote Doflamingo and the Birdcage on Dressrosa.", null,
                new List<OnePaceEpisode>
                {
                    new(1, "The Kingdom of Love, Passion, and Dance — Dressrosa!", "Luffy enters the Colosseum; Law's plan begins.", "700-726", null, new List<OnePaceVideoSource> { new(OnePaceLanguage.Sub, OnePaceCut.Normal, 1080, "p_dress_01") }),
                    new(2, "The Birdcage Closes In! Doflamingo's King Kong Gun", "Doflamingo activates the Birdcage; Luffy breaks free from Sugar's curse.", "727-761", null, new List<OnePaceVideoSource> { new(OnePaceLanguage.Sub, OnePaceCut.Normal, 1080, "p_dress_02") }),
                    new(3, "Gear Fourth — Luffy vs. Doflamingo!", "Luffy uses Gear Fourth; the Birdcage is stopped.", "762-801", null, new List<OnePaceVideoSource> { new(OnePaceLanguage.Sub, OnePaceCut.Normal, 1080, "p_dress_03") })
                }),
            new("zou", "Zou", false, "802-825", "The crew reaches the living elephant Zou and uncovers the mysteries of the Road Poneglyphs.", null,
                new List<OnePaceEpisode>
                {
                    new(1, "A Vast Ocean! The Land of Wano and the Ancient Kingdom of Zou", "The crew discovers Zou and meets the Minks.", "802-825", null, new List<OnePaceVideoSource> { new(OnePaceLanguage.Sub, OnePaceCut.Normal, 1080, "p_zou_01") })
                }),
            new("whole-cake-island", "Whole Cake Island", false, "826-902", "Sanji is lured to Big Mom's territory for a political wedding; the crew stages a rescue.", null,
                new List<OnePaceEpisode>
                {
                    new(1, "The Yonko Big Mom! The Tea Party of Doom", "The crew infiltrates Whole Cake Island; Sanji's past is revealed.", "826-858", null, new List<OnePaceVideoSource> { new(OnePaceLanguage.Sub, OnePaceCut.Normal, 1080, "p_cake_01") }),
                    new(2, "The Marriage of the Century! The Big Mom and Vinsmoke Alliance", "Sanji's reunion with Luffy; the assassination plot unfolds.", "859-882", null, new List<OnePaceVideoSource> { new(OnePaceLanguage.Sub, OnePaceCut.Normal, 1080, "p_cake_02") }),
                    new(3, "Big Mom's Rampage! The Escape from Whole Cake Island", "Luffy defeats Katakuri; the crew escapes.", "883-902", null, new List<OnePaceVideoSource> { new(OnePaceLanguage.Sub, OnePaceCut.Normal, 1080, "p_cake_03") })
                }),
            new("wano", "Wano", false, "903-1057", "The crew storms the Beast Pirates' stronghold in Wano Country to overthrow Kaido.", null,
                new List<OnePaceEpisode>
                {
                    new(1, "Wano Act 1 — Arrival! Infiltration!", "Luffy and Zoro arrive in Wano; the rebellion begins.", "903-954", null, new List<OnePaceVideoSource> { new(OnePaceLanguage.Sub, OnePaceCut.Normal, 1080, "p_wano_01") }),
                    new(2, "Wano Act 2 — Onigashima Raid!", "The alliance storms Onigashima castle.", "955-1009", null, new List<OnePaceVideoSource> { new(OnePaceLanguage.Sub, OnePaceCut.Normal, 1080, "p_wano_02") }),
                    new(3, "Wano Act 3 — Luffy vs. Kaido! Gear Fifth!", "Luffy unlocks Gear Fifth; Kaido is defeated.", "1010-1057", null, new List<OnePaceVideoSource> { new(OnePaceLanguage.Sub, OnePaceCut.Normal, 1080, "p_wano_03") })
                })
        };
    }
}
