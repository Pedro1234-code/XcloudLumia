#include "pch.h"
#include "MainPage.xaml.h"
using namespace Windows::UI::Xaml;
using namespace Windows::UI::Xaml::Controls;
namespace GreenVitaUwp {
MainPage::MainPage() { InitializeComponent(); client = ref new XboxClient(); if (client->HasLogin()) { SignInButton->Content = "Load Xbox games"; StatusText->Text = "Saved Xbox login found."; } }
void MainPage::SignIn_Click(Object^, RoutedEventArgs^) { SignInButton->IsEnabled = false; StatusText->Text = "Contacting Microsoft sign-in…"; create_task(client->BeginOrLoadAsync()).then([this](task<void> t) { try { t.get(); if (!client->IsAuthorized()) { CodeText->Text = client->UserCode; StatusText->Text = "On another device, visit " + client->VerificationUri; StartPolling(); } else { CodeText->Text = ""; ShowCatalog(); } } catch (Exception^ ex) { StatusText->Text = ex->Message; SignInButton->IsEnabled = true; } }, task_continuation_context::use_current()); }
void MainPage::StartPolling() { pollTimer = ref new Windows::UI::Xaml::DispatcherTimer(); pollTimer->Interval = Windows::Foundation::TimeSpan(3 * 10000000LL); pollTimer->Tick += ref new EventHandler<Object^>(this, &MainPage::PollTick); pollTimer->Start(); }
void MainPage::PollTick(Object^, Object^) { pollTimer->Stop(); create_task(client->PollDeviceCodeAsync()).then([this](task<bool> t) { try { if (t.get()) { CodeText->Text = ""; StatusText->Text = "Signed in."; ShowCatalog(); } else { pollTimer->Start(); } } catch (Exception^ ex) { StatusText->Text = ex->Message; SignInButton->IsEnabled = true; } }, task_continuation_context::use_current()); }
void MainPage::ShowCatalog() { SignInButton->IsEnabled = false; StatusText->Text = "Loading Xbox Cloud Gaming catalog…"; create_task(client->LoadCatalogAsync()).then([this](task<Windows::Foundation::Collections::IVector<GameItem^>^> t) { try { GamesList->ItemsSource = t.get(); StatusText->Text = "Choose a game. Streaming transport is the next connection layer."; SignInButton->Content = "Xbox account connected"; } catch (Exception^ ex) { StatusText->Text = ex->Message; SignInButton->IsEnabled = true; } }, task_continuation_context::use_current()); }
}
