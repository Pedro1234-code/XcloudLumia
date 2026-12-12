#include "pch.h"
#include "App.xaml.h"
#include "MainPage.xaml.h"
using namespace Windows::ApplicationModel::Activation;
using namespace Windows::UI::Xaml;
using namespace Windows::UI::Xaml::Navigation;
namespace GreenVitaUwp {
App::App() { InitializeComponent(); Suspending += ref new SuspendingEventHandler(this, &App::OnSuspending); }
void App::OnLaunched(LaunchActivatedEventArgs^ e) { auto root = dynamic_cast<Frame^>(Window::Current->Content); if (!root) { root = ref new Frame(); Window::Current->Content = root; } if (root->Content == nullptr) root->Navigate(Windows::UI::Xaml::Interop::TypeName(MainPage::typeid), e->Arguments); Window::Current->Activate(); }
void App::OnSuspending(Platform::Object^, Windows::ApplicationModel::SuspendingEventArgs^) {}
}
