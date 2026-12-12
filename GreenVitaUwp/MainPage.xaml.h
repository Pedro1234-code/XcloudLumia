#pragma once
#include "MainPage.g.h"
#include "XboxClient.h"
namespace GreenVitaUwp { public ref class MainPage sealed : public Windows::UI::Xaml::Controls::Page { XboxClient^ client; Windows::UI::Xaml::DispatcherTimer^ pollTimer; public: MainPage(); private: void SignIn_Click(Platform::Object^ sender, Windows::UI::Xaml::RoutedEventArgs^ e); void StartPolling(); void PollTick(Platform::Object^ sender, Platform::Object^ e); void ShowCatalog(); }; }
