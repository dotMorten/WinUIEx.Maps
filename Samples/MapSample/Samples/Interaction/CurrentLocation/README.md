# Current location

Allow Windows location access to position a map icon at the latest reported coordinates. The map animates to the location using `TrySetViewAsync`.

[CurrentLocationPage.xaml.cs](CurrentLocationPage.xaml.cs) requests permission, obtains the first position and handles subsequent updates from `Geolocator`.

![Current location sample showing a demo position at the Space Needle in Seattle](https://github.com/user-attachments/assets/a1d552fd-339d-4656-b3bf-6b2c1a9c0f51)
