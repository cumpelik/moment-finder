# How MomentFinder works

What each part does, in detail. The short version is in the [README](../README.md).

- Finding: [Library](#library), [Search by description](#search-by-description),
  [People](#people-across-years-and-places), [Best moments](#best-moments), [Moved files](#moved-files)
- Looking: [Viewer and slideshow](#viewer-and-slideshow), [Memories](#memories), [Buckets](#buckets),
  [360 photos and videos](#360-photos-and-videos), [Apple Photos](#apple-photos)
- Cloud: [The library in a cloud](#the-library-in-a-cloud), [A folder and the cloud](#a-folder-and-the-cloud),
  [A folder in the cloud as a source](#a-folder-in-the-cloud-as-a-source),
  [Videos in the cloud](#videos-in-the-cloud), [Changing a folder that lives in the cloud](#changing-a-folder-that-lives-in-the-cloud),
  [Read-only sources](#read-only-sources)
- More computers: [Recovery string](#recovery-string), [One library for the family](#one-library-for-the-family)

## Library

Folders (and cloud folders) are the sources: incremental scan, EXIF and video metadata, thumbnails.
Folders on this computer are watched: two minutes after the last change a folder is scanned again (and its
backup follows); a disk connected later is scanned too.
A folder on the left that is not gone through yet has a small clock (a cloud: only known from the cloud's
list, not read yet), summed up over the folders in it; its tip says how many wait for the people and for the
search. With Ctrl or Shift several folders are chosen together: their photos show together, and their own tab
(Folders) plays their memories.

## Search by description

In Czech or English ("lyžař", "beach at sunset 2023", "video narozeniny"),
with filters for year (`2023`, `2019-2021`), kind (`foto`, `video`) and people by name (`Eva lyže 2024`).
Videos are searched frame by frame; a found video shows and starts at the matching moment.

## People across years and places

Faces are grouped; name a group once ("Who is this?") and the person
is followed through the years (each confident match extends the person, so a child is recognized as it
grows). Only the face you see is taken as your word: the rest of the group is found from it by the same matching
as everywhere else, so a group that mixed several people (helmets and goggles look alike) does not name all of them.
Within one event (a ski day) people keep their clothes, so a skier in a helmet and goggles is
recognized by the jacket, also through video tracks. What the analysis is unsure of goes to
**Review suggestions**: the guesses for one person are shown together ("Is this Eva?") with the whole photo of the
one you point at below them (when and where it was taken), you click the ones that are somebody else and answer for
the rest at once. Somebody not named yet who looks like a named person (a brother,
a sister) is not guessed photo by photo: the group is asked about once in "Who is this?".
In the viewer, **Who is who** shows the boxes: click one to say who it is.

A photo without a date of its own (a camera whose clock was never set, a scan) takes the date its folder or file
name says: `2007/01_07_2007_Chorvatsko`, `2008_10 Anglie`, `2005_Svatba`, `IMG-20190102-WA0001.jpg`.

## Best moments

In the sidebar: videos where somebody you named is big on the screen for a few seconds, the
best first; they play just those moments. Worked out from what the people analysis knows (who, how big, how
long), nothing is analyzed again.

## Moved files

A photo or video moved or renamed (also to another source) is recognized by its content
and keeps its thumbnail, people, buckets and analysis.

## Viewer and slideshow

Play all, Shuffle, photos for N seconds, videos whole or only the matching part.

## Memories

A page on the left: choose who (one or more named people, any of them or only where they are together;
nobody means everybody), where (the whole library, a source, one folder or several chosen together on the
left, like two days of a trip without the videos made of it beside them), the years, photos and videos or
only one of them, the order (oldest first, newest first, shuffled) and how much: everything, the best of each
year (about N minutes a year) or the best of it all (about N minutes in total). What that gives shows right
below as pictures in the order they play; a shot is taken out with the cross on it. A person's tab and a
folder's tab open the page for them.

Of a video only the moments play where the chosen people are big on the screen, each at most as long as
chosen. When not everything fits the asked length, the best is taken and spread over the days, months and
years, so one afternoon of a hundred photos does not take the place of the rest of the year, and over the
people: each shot of somebody makes their next ones count a little less, so everybody gets a part and who is
on more of them still more. Of a series of
the same view (the same people at the same spot a few seconds apart) only the best photo is taken then.

Memories of a folder (a trip) start with nobody chosen and three minutes in total: the photos with the people
you named first, the best moments of the videos, and of a video nobody named is in (the view from the top) its
calmest part. The scenes are not all of one length: a moment plays as long as it lasts, a short one a little
over the shortest scene, a long one somewhere between the middle and the longest, a view without people
somewhere in the shorter part. The same plan made again keeps the same lengths.

The show never stops to load: the next shot is prepared behind the one on screen (a video stands opened on
its first picture, silent) and the two change places with a short fade. A file that is not here from the cloud
when its turn comes lets another shot play in its place and comes right after it; one that is late twice is
left out, and the page says which ones were. A cloud that does not answer at all for a while (its gate did
not start) leaves the shots where they are: the show waits and says so, then goes on. 360 photos are not in
Memories. The views of 360 videos (below) are made while the show plays, one after another in the order they
come (the rest plays meanwhile, the bar says how far the next view is); they are kept, so the next show and a
video made of the same shots take them at once.

Music from the folder chosen on the page plays under the show too (a switch on the page and in the show's
bar, the key M): the pieces in a new order each time. A slider (Voices to Music, on the page and in the bar)
sets the music against the videos' own sound, for the show and for the videos made: by default the music is
in front and the voices quieter. The shots change on the beat of the music here too, as in a video made
(below): each one stays a little longer or shorter so the next comes on a beat. A scene of a video lasts between two lengths set on the page (6 to 12 s at
first): a shorter moment gets some of the video around it. Next always answers at once: when the next shot
is still coming from the cloud the bar says so, and Next again goes further.

**360 videos** in Memories get a view that follows the people, as a camera operator would: turned to the
person, close enough that they are about half of the picture's height, wider while others are near them, never
jerky. Through a 360 video the view goes from one person to another the way a camera operator would choose:
each scene follows the one most worth it from there on, somebody already followed counts less (the more so
right after their own scene, and nobody is followed more than twice in a row or four times in a video), and a
scene ends early when somebody more worth it comes. So while several people
ski together the scenes take turns among them; the best of them are taken, and the same seconds of a video are
not shown twice. The one holding the camera (in the hand or on a stick) is in every moment of every 360 video,
so they are handled by themself: their scenes give way to everybody else's (they are shown where nobody else
is), and a slider on the page (In 360 videos show the one holding the camera) says in about how many of the 360
scenes: 15 % unless changed, all the way to the left never. They are told by being tall in the picture all the
time; their figure at a moment is the steadiest of their tall tracks, and a view of them shows them from the
head down (they are too near to fit). What the analysis finds of them besides is not somebody to follow: a
glove, a sleeve or the jacket's front in their figure or right beside it, their legs, skis and shadow right
under the camera, the hand on the camera (as tall as a figure, but never with a face). People as near as them
with a face of their own, at another side of the camera (in a cabin), are people as any. With nobody chosen, people
without a name are followed too when they are seen for at least five seconds (one of the group, not a skier
passing by), after the named ones. A 360 video the people analysis has not looked at yet gives a view ahead,
and the page says how many those are. The camera's motion sensors tell about the ride too (a folder of a trip,
the original on this computer): a jump (the camera felt almost no weight for at least 0.3 s; the light moment
between two short turns is shorter) is a scene of its own, marked with a skier on its tile, and the scenes of a
hard ride (the snow shakes the camera) count a little more than standing about; a view ahead goes where the
ride is hardest. The view is made from the
original's two lenses at their full size (sharp when zoomed in, leveled by the camera's motion sensors at the
moment each picture was taken, so a video at 25 pictures a second is as steady as one at 30), on this
computer or in the cloud. Where the two lenses meet, the seam must
not show: held in the hand the camera turns all the time, so the seam wanders through a view that itself
stands still. The lenses are fitted to each other first (the camera's own calibration leaves them up to two
degrees apart: the first time a camera is seen a few of its pictures are looked at, a few seconds, and its
back lens is turned and scaled until the two meet). That fits one distance only, as the lenses stand a few
centimetres apart: something nearer on the seam lost its middle, something farther showed twice (a letter of
a snowboard's name). So in every picture, all around the seam, a strip of one lens is looked for in the
other, and each lens is moved across the seam by half of what they are apart there (nearer than about half a
metre, the hand holding the camera, nothing brings them together). And the light: the sun from the side tints
a lens along its edge (a pink band on the snow beside the seam), which is taken away from each lens by
comparing its edge with itself a little further in; what the lenses then still differ by in brightness and
colour goes to the middle of the two, all around for the whole lens, at one place of the seam fading out
away from it. A 360 video that is only in the cloud is taken too, read from the original there: of a big one
only the part of each shot comes (8 seconds of a 1.9 GB video: about 140 MB), a small one (under 400 MB) is
downloaded whole and stays for the next video while the cache has room. The playing copy is used only when the
cloud cannot be reached.
Making a view takes a while (the original is two 4K videos): about three to six times its length on a
processor, less with a graphics card that decodes HEVC.

**Make a video** turns what the page shows into a file (MP4, 1920 x 1080, H.264 and AAC: it plays on a phone
and a television). Photos zoom slowly, towards the person you named on them; shots fade into each other for
half a second; an upright photo or video stands on a blurred copy of itself; the videos keep their sound.
The title (the folder of a trip, the names of the people, or what you type) opens it with the month or the
years. Music comes from a folder you choose once: pieces of it play under the whole video, quieter while a
video has its own sound. The shots change on the beat of the music: the application listens for the beats,
then makes each shot up to a little over a second longer or shorter so the middle of its fade falls on one, the
first beat of a bar most (a video never longer than it is, a view of a 360 video never longer than it was
made). Music without a clear beat (a held tone, rain) leaves the shots as they are. Nothing is asked when you make one: it is saved to the videos' folder under its
title, made in the background (its card on the page and What is going on show how far it is, with Stop and
Pause), and goes on after a restart with the shots already made. A file that does not open is left out and
said. HDR videos of phones are mapped down to ordinary colours, a camcorder's interlaced video is
deinterlaced. Videos in the cloud are cut where they are (MP4 and MOV) or fetched first (the other kinds).

`momentfinder memories --person Eva --per-year 3` lists what would play; with `--movie eva.mp4 --music <folder>`
it is made into a video.

## Buckets

A bucket is a photo book in the making: Add to bucket puts the selection in, `Ctrl+Left/Right` changes the
order, Copy to folder exports the originals numbered `001_`, `002_`...

## 360 photos and videos

Insta360 .insv / .insp originals: drag to look around, the wheel zooms; the search
and the people analysis look at six views around, and with only someone's moments the view turns to them.
The camera's gyroscope and accelerometer (in the file's trailer) level the picture: the horizon stays level and
people upright however the selfie stick is held, also for the analysis. Somebody riding away is looked at
closer (a narrow view from the lenses at full detail) and lost pieces of their way are joined, so the view can
follow one person through a whole run. Two 4K fisheye streams do not decode in
real time everywhere, so a light playing copy (one leveled 2880 x 1440 picture, encoded with the graphics card
where ffmpeg has one) is made in the background, or first when a video is opened, with its progress and a Stop.

## Apple Photos

On macOS, with "Download Originals to this Mac" the originals of the Photos library are
regular files; Sources + offers the library (needs the Photos or Full Disk Access permission).

## The library in a cloud

In Settings (via rclone). The library itself, that is index (names, people, buckets,
sources, settings), search vectors, thumbnails and the clouds' settings, is kept in a storage you give there:
IDrive e2 (two keys; its address is found by them) or another S3 compatible storage (address, two keys), with
a bucket that is made if it is not there,
Amazon S3, OneDrive, Google Drive or a folder. It is stored there as it is (it is of use to MomentFinder only);
the one thing that must not be readable, the access keys of your clouds, is encrypted on this computer before
the upload (rclone crypt) with a key the application makes itself.

## A folder and the cloud

The cloud button of a source in the sidebar connects a folder with a storage,
encrypted or not (per folder, a key made by the application and kept in the library), in one of three ways:

- *Backup*: the folder stays the main one. What is added is uploaded, what is moved or renamed is moved in the
  cloud too (same size and time at a new place: nothing is uploaded again), what is deleted waits for the
  user's word (delete in the cloud too, or bring back). Compared two minutes after a change and every hour.
  Other computers of the library see it only for looking; one of them can take it over (download, then it is
  its folder and backup).
- *Clone to the cloud* (nothing here is deleted): the clone is in the sidebar at once, with how far its copy is
  (its cloud button stops it); once all files are there it is a source of its own that every computer may
  change; the folder here stays as a separate source and its files get their twins'
  thumbnails and analysis without being read again. Keep it on this computer again: download, backed up.
- *Add it to a folder you have in the cloud* (several folders made one): the files are copied into a cloud
  folder of the library, into a folder of their own inside it or straight in. Only added: nothing there is deleted
  or written over, a file already there is skipped, another file of the same name goes beside it as `name (2).jpg`.
  The folder here stays as it is; a break (a disk away, the app closed) goes on where it stopped.

A small file in the cloud folder (`.medialens-folder.json`) says which way it is and whose it is.

## A folder in the cloud as a source

SOURCES +, Folder in the cloud: photos put into a storage by other means
(its own app, another program) are added from there, browsing its folders; files are fetched when needed.

## Videos in the cloud

A video in the cloud plays while it comes: it starts in about a second and can be moved in, the whole file
is not downloaded first (rclone serves the folder to the player on this computer only, over several connections,
decrypting on the way). A video without sound, such as a time-lapse, needs its first 15 seconds before it moves.
360 videos are downloaded whole to play (leveling them needs the whole file), and so is any video the player
cannot read this way. Until then a 360 video shows the moment as a still picture, leveled: only the file's
index, the camera's motion and one key frame of each lens are read (a few seconds, the bar shows how far), and
another moment of the same video reads only its key frames. Thumbnails of cloud videos are read from the stream too.
For the search and the people a cloud video is downloaded once and looked at for both while it is here. The same
file in two folders (a camera's folder kept twice) is looked at once: the copy gets its people from it and is not
downloaded for them.

## Prepared for watching

Right click on a folder in the cloud (or its button on the Cloud folder tab), Prepare for watching: everything
in it comes to this computer in the background, so an evening of watching does not wait for downloads. With Ctrl
or Shift on the left, several folders go together. It says first how much that is and how much room the disk has.
360 videos get their light playing copy, and their originals may go again; a video whose people were not looked
for yet gets them while it is here. The folder shows a download mark while it comes and popcorn when it is all
here; What is going on shows which file it is on. Prepared folders stay beyond the cache's limit until you
release them (the same menu or button), or until the disk runs short of space, then the least recently used goes
first. Preparing comes before the rest of the work on the pictures.

## Changing a folder that lives in the cloud

A source opens its folders under it on the left (the arrow before it), like in a file manager; choosing a
folder shows it with the folders in it, and the Cloud folder tab above the photos has what can be done there.
Upload shows a browser of this computer (or of another storage: another bucket, a OneDrive, a Google Drive) on the
right; files and whole folders are dragged from it onto the folder on the left they should be in, or onto a new
one (New folder). Files dragged in from the file manager go the same way. Photos are moved by dragging them onto a
folder on the left (or Move), whole folders are moved, renamed and deleted with Move folder, Rename folder and
Delete folder (also in the folder's right click menu), photos deleted with Delete.

Each is done in the background, file by file, several at once: a break goes on where it stopped, a file that
did not go is kept with its reason and tried again, and what still does not go waits in What is going on (on
the left, and a note above the photos). Nothing is written over: the same file is left, another one of that name goes
beside it as `name (2).jpg`. An uploaded photo is read from the file here, not downloaded again; a moved one
keeps everything known of it (people, buckets), on every computer of the library. Deleting is for good.

## Read-only sources

The source's tab above the photos (or its right click menu): nothing in it is deleted, moved or added from
MomentFinder and it is not removed from the library, until read-only is turned off with the password (one for all,
chosen the first time); it is read-only again when turned on or at the next start. A guard against mistakes in
MomentFinder, not against whoever has the storage's keys.

## Recovery string

One string (Settings, Show my recovery string) holds the way to that storage and that key.
On a second or new computer, paste it (Settings, Your library on this computer too, also offered by an empty
library): the library is copied there in the background (the main window shows how far, it goes on after a
restart) and opens at the next start, as it was. Folders that are not on that computer are browsed from the cloud,
files fetched into a cache when opened (half of what the disk has free, at least 10 GB; the least recently used go
first). Whoever has the string gets into the storage.

## One library for the family

Settings, Share this library: several computers use one library at the same
time. Every folder in the cloud (backed up, cloned or added from the cloud) shows on all of them; removed on one, it
is removed on all (the files stay). Names, who is (not) on a face, buckets and their order are the same everywhere.

How it is done: each computer sends its changes as files of its own into `.medialens/shared/journal/<computer>/`
and takes in the others' every minute; of two changes of one thing the later counts. Which files a folder has is
said by the computer that puts them into the cloud, so every computer shows the same photos, only those really
there, without downloading them. Thumbnails, search data and the people found in the pictures are made once, by one
of the computers, and stored once (`.medialens/shared/content/`): the others take them from there. What one computer
found or is looking for, no other looks for. Who is who, and every correction of it, is the same on all of them. A computer that was off for weeks catches up at its next start: What is going on says
how far it is, new folders show as they come. While something the other computers made is not here yet, it says "Not
complete yet" and how many photos and videos wait, and tries again every minute; "Everything is ready" means all of it.

A computer joins with the recovery string (or "Join the shared library" when it has the cloud already): it takes
the newest summary of the library (`.medialens/shared/snapshot/`) and the changes since, and keeps its own folders
with everything found in them and what was named on it. Folders only on one computer's disk stay its own.
The backup each computer kept of its library before (`.medialens/<computer>-<id>/`) is removed by that computer
a few days after it joined, once everything it computed is in the shared library.
Each installation has its own place in a bucket (`media-lens-<id>`), so several libraries share one bucket.
